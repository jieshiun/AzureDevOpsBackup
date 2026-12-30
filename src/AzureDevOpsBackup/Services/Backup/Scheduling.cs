using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.AzureDevOps;
using AzureDevOpsBackup.Services.Storage;
using System.Globalization;

namespace AzureDevOpsBackup.Services.Backup;

public sealed record ScheduleRule(string Mode, string? LocalTime, DateTimeOffset EffectiveFrom, string Source);
public sealed record ScheduleSlot(DateTimeOffset Due, string Key, bool Missed);

public sealed class Scheduling(BackupStorage storage, JobStore jobs, Discovery discovery, LeaseManager leases,
    SystemConfiguration settings, TimeProvider clock)
{
    public static ScheduleRule Effective(IEnumerable<ScheduleRule> rules) =>
        rules.FirstOrDefault(rule => rule.Mode != "Inherit") ?? new("Off", null, DateTimeOffset.MinValue, "Global");

    public static ScheduleSlot? Due(ScheduleRule schedule, DateTimeOffset now, DateTimeOffset firstSeen, int catchUpHours)
    {
        if (schedule.Mode != "Daily" || !TimeOnly.TryParseExact(schedule.LocalTime, "HH:mm", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var local))
            return null;
        var taipei = TimeZoneInfo.ConvertTime(now, JobStore.Taipei);
        var day = DateOnly.FromDateTime(taipei.DateTime);
        if (local > TimeOnly.FromDateTime(taipei.DateTime))
            day = day.AddDays(-1);
        var date = day.ToDateTime(local);
        var due = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date, JobStore.Taipei), TimeSpan.Zero);
        if (due < schedule.EffectiveFrom || due < firstSeen)
            return null;
        return new(due, "SLOT_" + day.ToString("yyyyMMdd", CultureInfo.InvariantCulture), now - due > TimeSpan.FromHours(catchUpHours));
    }

    public static DateTimeOffset? Next(ScheduleRule schedule, DateTimeOffset now)
    {
        if (schedule.Mode != "Daily" || !TimeOnly.TryParseExact(schedule.LocalTime, "HH:mm",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var at))
            return null;
        var anchor = schedule.EffectiveFrom > now ? schedule.EffectiveFrom : now;
        var taipei = TimeZoneInfo.ConvertTime(anchor, JobStore.Taipei);
        var day = DateOnly.FromDateTime(taipei.DateTime);
        var date = day.ToDateTime(at);
        if (date <= taipei.DateTime)
            date = date.AddDays(1);
        return new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(date, JobStore.Taipei), TimeSpan.Zero);
    }

    public async Task<List<BackupTask>> ReadTasksAsync(CancellationToken ct)
    {
        var tasks = new List<BackupTask>();
        await foreach (var row in storage.Query(BackupTask.Table, $"PartitionKey eq {BackupTask.Partition}", ct))
            if (!BackupTask.IsDeleted(row))
                tasks.Add(BackupTask.Read(row));
        return tasks;
    }

    public async Task<ScheduleRule> ReadEffectiveAsync(BackupTarget target, CancellationToken ct)
    {
        var effectiveFrom = DateTimeOffset.MinValue;
        foreach (var key in new[] { "Repository_" + target.RepoKey, "Project_" + target.ProjectId,
                     "Organization_" + target.OrgKey, "Global" })
        {
            var row = await storage.ReadAsync("BackupSchedules", "SCOPE", key, ct);
            if (row?.GetDateTimeOffset("EffectiveFromUtc") is { } timestamp && timestamp > effectiveFrom)
                effectiveFrom = timestamp;
            if (row?.GetString("Mode") is "Daily" or "Off")
                return new(row.GetString("Mode")!, row.GetString("LocalTime"), effectiveFrom, key);
        }
        return Effective([]) with { EffectiveFrom = effectiveFrom };
    }
    public async Task SyncAsync(TableEntity org, CancellationToken ct)
    {
        await using var lease = await leases.TryAcquireAsync("sync/" + org.RowKey, ct);
        if (lease is null)
            return;
        var latest = await storage.ReadAsync("Organizations", "ORG", org.RowKey, lease.Token);
        if (latest?.GetBoolean("Enabled") == true)
            await discovery.SynchronizeAsync(latest, lease.Token);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await using var lease = await leases.TryAcquireAsync("schedule", ct);
        if (lease is null)
            return;
        var token = lease.Token;
        var now = clock.GetUtcNow();
        var config = await settings.GeneralAsync(token);
        var currentMinute = TimeZoneInfo.ConvertTime(now, JobStore.Taipei).ToString("HH:mm", CultureInfo.InvariantCulture);
        var tasks = await ReadTasksAsync(token);
        var taskSlots = tasks.Select(task => (Task: task, Slot: Due(task.Rule, now, DateTimeOffset.MinValue, config.CatchUpHours)))
            .Where(item => item.Slot is not null).Select(item => (item.Task, Slot: item.Slot!)).ToList();

        var targets = await jobs.TargetsAsync(token);
        var dueByRepo = new Dictionary<string, ScheduleSlot>(StringComparer.Ordinal);
        foreach (var target in targets.Where(target => target.Eligible))
        {
            var rule = await ReadEffectiveAsync(target, token);
            var repo = await storage.ReadAsync("Repositories", target.ProjectId, target.RepoKey, token);
            if (Due(rule, now, repo?.GetDateTimeOffset("FirstSeenUtc") ?? DateTimeOffset.MinValue, config.CatchUpHours) is { } slot &&
                await storage.ReadAsync(JobStore.Jobs, target.RepoKey, slot.Key, token) is null)
                dueByRepo.Add(target.RepoKey, slot);
        }
        var syncOrganizations = targets.Where(t => dueByRepo.TryGetValue(t.RepoKey, out var slot) && !slot.Missed)
            .Select(t => t.OrgKey).ToHashSet(StringComparer.Ordinal);
        var taskSyncTimes = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var (task, slot) in taskSlots.Where(item => !item.Slot.Missed))
        {
            var taskOrganizations = task.Scope.Organizations.Concat(targets.Where(task.Scope.Includes).Select(target => target.OrgKey));
            foreach (var orgKey in taskOrganizations)
                if (slot.Due > taskSyncTimes.GetValueOrDefault(orgKey))
                    taskSyncTimes[orgKey] = slot.Due;
        }

        await foreach (var org in storage.Query("Organizations", $"PartitionKey eq {"ORG"} and Enabled eq {true}", token))
        {
            var lastAttempt = org.GetDateTimeOffset("LastSyncAttemptUtc");
            var lastLocal = lastAttempt is { } previous
                ? TimeZoneInfo.ConvertTime(previous, JobStore.Taipei) : (DateTimeOffset?)null;
            var local = TimeZoneInfo.ConvertTime(now, JobStore.Taipei);
            if (syncOrganizations.Contains(org.RowKey) ||
                taskSyncTimes.TryGetValue(org.RowKey, out var taskDue) && (lastAttempt is null || lastAttempt < taskDue) ||
                string.CompareOrdinal(currentMinute, config.SyncTime) >= 0 && lastLocal?.Date != local.Date)
                await SyncAsync(org, token);
        }

        var batches = new Dictionary<string, string>(StringComparer.Ordinal);
        var eligibleTargets = (await jobs.TargetsAsync(token)).Where(target => target.Eligible).ToList();
        foreach (var target in eligibleTargets)
        {
            if (!dueByRepo.TryGetValue(target.RepoKey, out var due))
                continue;
            if (due.Missed)
            {
                var row = BackupStorage.Row(target.RepoKey, due.Key, now);
                row["DueUtc"] = due.Due;
                row["Missed"] = true;
                try
                {
                    await storage[JobStore.Jobs].AddEntityAsync(row, token);
                    await storage.AuditAsync(now, "Schedule", target.RepoKey, "Missed", due.Key, token, category: "System");
                }
                catch (RequestFailedException e) when (e.Status == 409) { }
                continue;
            }
            var currentRule = await ReadEffectiveAsync(target, token);
            var currentRepo = await storage.ReadAsync("Repositories", target.ProjectId, target.RepoKey, token);
            if (Due(currentRule, clock.GetUtcNow(), currentRepo?.GetDateTimeOffset("FirstSeenUtc") ??
                    DateTimeOffset.MinValue, config.CatchUpHours) is not { } currentSlot || currentSlot != due)
                continue;
            var org = await storage.ReadAsync("Organizations", "ORG", target.OrgKey, token);
            if (org?.GetBoolean("Enabled") != true || org.GetString("SyncState") != "Succeeded")
                continue;
            if (!batches.TryGetValue(due.Key, out var batch))
                batches.Add(due.Key, batch = Guid.NewGuid().ToString("N"));
            var result = await jobs.EnqueueAsync(target, batch, "Scheduled", due.Key, "System", token, due.Due);
            if (result.Conflict)
                await storage.AuditAsync(now, "Schedule", target.RepoKey, "Conflict", due.Key, token, category: "System");
        }

        foreach (var (task, slot) in taskSlots)
        {
            var key = slot.Key + "_TASK_" + task.Id;
            var batch = BackupStorage.Key("task", task.Id, slot.Key);
            foreach (var target in eligibleTargets.Where(task.Scope.Includes))
            {
                if (await storage.ReadAsync(JobStore.Jobs, target.RepoKey, key, token) is not null)
                    continue;
                var repo = await storage.ReadAsync("Repositories", target.ProjectId, target.RepoKey, token);
                if (repo is null || repo.GetDateTimeOffset("FirstSeenUtc") is { } firstSeen && firstSeen > slot.Due)
                    continue;
                if (slot.Missed)
                {
                    var missed = BackupStorage.Row(target.RepoKey, key, now);
                    missed["DueUtc"] = slot.Due;
                    missed["Missed"] = true;
                    await storage[JobStore.Jobs].AddEntityAsync(missed, token);
                    await storage.AuditAsync(now, "BackupTask", task.Id, "Missed", target.RepoKey, token, category: "System");
                    continue;
                }
                var org = await storage.ReadAsync("Organizations", "ORG", target.OrgKey, token);
                if (org?.GetBoolean("Enabled") != true || org.GetString("SyncState") != "Succeeded")
                    continue;
                var result = await jobs.EnqueueAsync(target, batch, "Scheduled", key, "System", token, slot.Due,
                    taskName: task.Name, taskId: task.Id);
                if (result.Conflict)
                    await storage.AuditAsync(now, "BackupTask", task.Id, "Conflict", target.RepoKey, token, category: "System");
            }
        }
    }
}


