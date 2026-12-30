using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Options;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Git;
using AzureDevOpsBackup.Services.Notification;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;

namespace AzureDevOpsBackup.Controllers;

public sealed class OperationsController(BackupStorage storage, TimeProvider clock, JobStore jobs,
    SystemConfiguration settings, Notifications notifications, IMailSender mail, IWebHostEnvironment environment)
    : ManagementController(storage, clock)
{
    [HttpGet("/api/settings/general")]
    public async Task<IActionResult> General(CancellationToken ct) => Json(new
    {
        settings = await settings.GeneralAsync(ct),
        etag = (await Storage.ReadAsync("SystemSettings", "SETTINGS", "General", ct))?.ETag.ToString()
    });

    [HttpGet("/api/settings/mail")]
    public async Task<IActionResult> Mail(CancellationToken ct) => Json(new
    {
        settings = await notifications.ConfigurationAsync(ct),
        etag = (await Storage.ReadAsync("NotificationSettings", "SETTINGS", "Mail", ct))?.ETag.ToString()
    });

    [HttpPost("/api/settings/general")]
    public async Task<IActionResult> SaveGeneral([FromBody] SettingsInput<GeneralConfiguration> input, CancellationToken ct)
    {
        var values = input.Settings;
        if (values.Concurrency <= 0 || values.TimeoutMinutes is < 1 or > 1440 || values.CatchUpHours is < 0 or > 24 ||
            values.SasMinutes is < 1 or > 1440 || values.StaleHours < 1 ||
            values.RecordRetentionDays < 1 ||
            !ValidTime(values.SyncTime) || !ValidTime(values.CheckTime) || !ValidTime(values.PurgeTime))
            return Error(400, "InvalidGeneralSettings");
        return await SaveAsync("SystemSettings", "General", input.ETag, ct, row =>
        {
            row["Concurrency"] = values.Concurrency;
            row["TimeoutMinutes"] = values.TimeoutMinutes;
            row["CatchUpHours"] = values.CatchUpHours;
            row["SasMinutes"] = values.SasMinutes;
            row["SyncTime"] = values.SyncTime;
            row["CheckTime"] = values.CheckTime;
            row["PurgeTime"] = values.PurgeTime;
            row["RecordRetentionDays"] = values.RecordRetentionDays;
            row["StaleHours"] = values.StaleHours;
            row["BackupZip"] = values.BackupZip;
            row.Remove("PollSeconds");
        });
    }

    [HttpPost("/api/settings/mail")]
    public async Task<IActionResult> SaveMail([FromBody] SettingsInput<MailConfiguration> input, CancellationToken ct)
    {
        var values = input.Settings;
        if (values.SummaryMode is not ("Daily" or "AbnormalOnly" or "Off") || !ValidTime(values.SummaryTime) ||
            values.GroupMinutes is < 1 or > 1440)
            return Error(400, "InvalidMailSettings");
        var recipients = MailRecipients.Validate(values.To, values.Cc, values.Bcc);
        return await SaveAsync("NotificationSettings", "Mail", input.ETag, ct, row =>
        {
            row["ToJson"] = JsonSerializer.Serialize(recipients.To, JobStore.Json);
            row["CcJson"] = JsonSerializer.Serialize(recipients.Cc, JobStore.Json);
            row["BccJson"] = JsonSerializer.Serialize(recipients.Bcc, JobStore.Json);
            row["SummaryMode"] = values.SummaryMode;
            row["SummaryTime"] = values.SummaryTime;
            row["GroupMinutes"] = values.GroupMinutes;
        });
    }

    [HttpPost("/api/settings/mail/test")]
    public async Task<IActionResult> Test([FromBody] TestMailInput input, CancellationToken ct)
    {
        if (!input.Confirmed)
            return Error(400, "MailConfirmationRequired");
        var recipients = MailRecipients.Validate(input.To, input.Cc, input.Bcc);
        await AuditAsync("TestMail", "SendGrid", ct);
        var body = BackupMail.Create("測試郵件", [("環境", environment.EnvironmentName),
            ("寄送時間（台灣）", $"{TimeZoneInfo.ConvertTime(Now, JobStore.Taipei):yyyy-MM-dd HH:mm:ss}")]);
        var result = await mail.SendAsync(recipients, "[AzureDevOpsBackup] 測試郵件", body.Text, ct, body.Html);
        await AuditAsync("TestMail", "SendGrid", ct, result: result.State);
        return Json(result);
    }

    [HttpGet("/api/logs"), HttpGet("/api/audit"), HttpGet("/api/notifications")]
    public async Task<IActionResult> Monitor(string? cursor, string? jobId, string? result, string? action,
        DateTimeOffset? fromUtc, DateTimeOffset? toUtc, CancellationToken ct, int pageSize = 10,
        string? sort = null, string? direction = null)
    {
        var path = Request.Path.Value;
        var from = fromUtc ?? Now.AddDays(-30);
        var to = toUtc ?? Now;
        if (to < from || to - from > TimeSpan.FromDays(366) || jobId is { Length: > 256 })
            return Error(400, "InvalidMonitorFilter");
        var table = path == "/api/notifications" ? "NotificationSettings" : "AuditLogs";
        var rows = table == "NotificationSettings"
            ? Storage.Query(table, $"WindowStartUtc ge {from} and WindowStartUtc le {to}", ct)
            : Storage.Query(table, $"EventUtc ge {from} and EventUtc le {to}", ct);
        var category = path == "/api/audit" ? "Audit_" : "System_";
        var all = (await ReadRowsAsync(rows, ct)).Where(row => table == "NotificationSettings" ||
            row.PartitionKey.StartsWith(category, StringComparison.Ordinal)).ToArray();
        var filtered = all.Where(row =>
            (jobId is null || row.GetString("JobId") == jobId || row.GetString("CorrelationId") == jobId) &&
            (result is null || row.GetString("Result") == result || row.GetString("State") == result) &&
            (action is null || row.GetString("Action") == action || row.GetString("Kind") == action)).ToArray();
        static DateTimeOffset? EventTime(TableEntity row) => row.GetDateTimeOffset("EventUtc") ?? row.GetDateTimeOffset("WindowStartUtc");
        var ordered = SortRows(filtered, row => sort switch
        {
            "Action" or "Resource" or "Result" or "CorrelationId" or "UserName" or "IPAddress" or
                "Kind" or "State" or "Count" or "JobId" or "ProviderId" => Column(row, sort),
            _ => EventTime(row)
        }, sort is null || direction == "desc").ThenBy(row => row.PartitionKey, StringComparer.Ordinal)
            .ThenBy(row => row.RowKey, StringComparer.Ordinal);
        var actions = all.SelectMany(row => new[] { row.GetString("Action"), row.GetString("Kind") })
            .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).Select(value => new { value, label = value });
        var results = all.SelectMany(row => new[] { row.GetString("Result"), row.GetString("State") })
            .Where(value => !string.IsNullOrEmpty(value)).Distinct(StringComparer.Ordinal).Select(value => new { value, label = value });
        var jobOptions = path == "/api/logs" ? all.OrderByDescending(EventTime)
            .SelectMany(row => new[] { row.GetString("JobId"), row.GetString("CorrelationId") }.Where(value => !string.IsNullOrEmpty(value))
                .Select(value => new { value, label = row.GetString("Action") ?? "工作", time = EventTime(row) }))
            .DistinctBy(option => option.value) : null;
        return Page(ordered.Select(Present), cursor, pageSize, filtered.Length, new { action = actions, result = results, jobId = jobOptions });
    }

    [HttpGet("/api/dashboard")]
    public async Task<IActionResult> Dashboard(CancellationToken ct)
    {
        var targets = await jobs.TargetsAsync(ct);
        var config = await settings.GeneralAsync(ct);
        var now = Now;
        var local = TimeZoneInfo.ConvertTime(now, JobStore.Taipei);
        const int trendDays = 7;
        var firstDay = local.Date.AddDays(1 - trendDays);
        var window = new DateTimeOffset(firstDay, local.Offset).ToUniversalTime();
        var fromMonth = BackupStorage.Month(window);
        var toMonth = BackupStorage.Month(now);
        var history = await ReadRowsAsync(Storage.Query(JobStore.Histories,
            $"PartitionKey ge {fromMonth} and PartitionKey le {toMonth} and EndedUtc ge {window} and EndedUtc le {now}", ct), ct);
        var data = history.GroupBy(row => TimeZoneInfo.ConvertTime(row.GetDateTimeOffset("EndedUtc")!.Value, JobStore.Taipei).Date)
            .ToDictionary(group => group.Key, group => group.ToArray());
        var trend = Enumerable.Range(0, trendDays).Select(index =>
        {
            var day = firstDay.AddDays(index);
            var items = data.GetValueOrDefault(day) ?? [];
            var byStatus = items.ToLookup(row => row.GetString("Status"));
            return new
            {
                date = day.ToString("MM/dd", CultureInfo.InvariantCulture),
                completed = byStatus["Completed"].Count(),
                failed = items.Count(row => Notifications.Failure(row.GetString("Status"))),
                statusCounts = new
                {
                    completed = byStatus["Completed"].Count(),
                    failed = byStatus["Failed"].Count(),
                    timeout = byStatus["Timeout"].Count(),
                    interrupted = byStatus["Interrupted"].Count(),
                    cancelled = byStatus["Cancelled"].Count(),
                    skipped = byStatus["Skipped"].Count()
                },
                bytes = items.Sum(row => row.GetInt64("BundleBytes") + row.GetInt64("ZipBytes")) ?? 0L
            };
        }).ToArray();

        var targetsByKey = targets.ToDictionary(target => target.RepoKey, StringComparer.Ordinal);
        var repoRows = (await ReadRowsAsync(Storage["Repositories"].QueryAsync<TableEntity>(cancellationToken: ct), ct))
            .Where(row => targetsByKey.ContainsKey(row.RowKey)).ToArray();
        var recentSuccesses = history.Where(row => row.GetString("Status") == "Completed").ToArray();
        var recentRepoKeys = recentSuccesses.Select(row => row.GetString("R")).ToHashSet(StringComparer.Ordinal);
        var olderRepoRows = repoRows.Where(row => !recentRepoKeys.Contains(row.RowKey) &&
            row.GetDateTimeOffset("LastSuccessUtc") is { } last && last < window).ToArray();
        var oldestSuccess = olderRepoRows.Select(row => row.GetDateTimeOffset("LastSuccessUtc")).Min();
        IEnumerable<TableEntity> successful = recentSuccesses;
        if (oldestSuccess is { } first && first < window)
        {
            var firstMonth = BackupStorage.Month(first);
            var lastMonth = BackupStorage.Month(window.AddTicks(-1));
            var olderRepoKeys = olderRepoRows.Select(row => row.RowKey).ToHashSet(StringComparer.Ordinal);
            var filter = TableClient.CreateQueryFilter(
                $"PartitionKey ge {firstMonth} and PartitionKey le {lastMonth} and EndedUtc ge {first} and EndedUtc lt {window} and Status eq {"Completed"}");
            var older = await ReadRowsAsync(Storage[JobStore.Histories].QueryAsync<TableEntity>(filter,
                select: ["R", "EndedUtc", "BundleBytes", "ZipBytes"], cancellationToken: ct), ct);
            successful = successful.Concat(older.Where(row => row.GetString("R") is { } repo && olderRepoKeys.Contains(repo)));
        }
        var latestRepositoryBackups = successful
            .Where(row => row.GetString("R") is { } repoKey && targetsByKey.ContainsKey(repoKey))
            .GroupBy(row => row.GetString("R")!, StringComparer.Ordinal)
            .Select(group =>
            {
                var latest = group.MaxBy(row => row.GetDateTimeOffset("EndedUtc"))!;
                return new
                {
                    target = targetsByKey[group.Key],
                    bytes = (latest.GetInt64("BundleBytes") ?? 0) + (latest.GetInt64("ZipBytes") ?? 0)
                };
            }).ToArray();
        var staleBefore = now.AddHours(-config.StaleHours);
        var staleRepositories = repoRows
            .Where(row => row.GetDateTimeOffset("LastSuccessUtc") is { } last && last < staleBefore)
            .Select(row =>
            {
                var target = targetsByKey[row.RowKey];
                return new
                {
                    target.Repository, target.Project, target.Organization,
                    lastSuccessUtc = row.GetDateTimeOffset("LastSuccessUtc")
                };
            }).OrderBy(row => row.lastSuccessUtc).ThenBy(row => row.Organization, StringComparer.Ordinal)
            .ThenBy(row => row.Project, StringComparer.Ordinal).ThenBy(row => row.Repository, StringComparer.Ordinal).ToArray();
        return Json(new
        {
            repoTotal = targets.Count, repoEnabled = targets.Count(row => row.Eligible),
            today = trend[^1], active = (await ReadRowsAsync(Storage.Query(JobStore.Jobs, $"Status eq {"Running"}", ct), ct)).Count,
            pending = (await ReadRowsAsync(Storage.Query(JobStore.Jobs, $"Status eq {"Pending"}", ct), ct)).Count,
            reposWithoutSuccessfulBackup = repoRows.Count(row => row.GetDateTimeOffset("LastSuccessUtc") is null),
            trend,
            top = latestRepositoryBackups.OrderByDescending(item => item.bytes).ThenBy(item => item.target.RepoKey, StringComparer.Ordinal)
                .Take(10).Select(item => new { repo = item.target.Repository, item.bytes }),
            topProjects = latestRepositoryBackups.GroupBy(item => (item.target.OrgKey, item.target.ProjectId))
                .Select(group => new
                {
                    project = group.First().target.Project,
                    projectId = group.Key.ProjectId,
                    bytes = group.Sum(item => item.bytes)
                })
                .OrderByDescending(item => item.bytes).ThenBy(item => item.projectId, StringComparer.Ordinal)
                .Take(10).Select(item => new { item.project, item.bytes }),
            recentFailures = history.Where(row => !JobStore.IsHistoryDeleted(row) && Notifications.Failure(row.GetString("Status")))
                .OrderByDescending(row => row.GetDateTimeOffset("EndedUtc")).ThenBy(row => row.RowKey, StringComparer.Ordinal)
                .Select(Present),
            staleRepositories,
            asOfUtc = now
        });
    }

    [HttpGet("/api/health")]
    public async Task<IActionResult> Health(CancellationToken ct)
    {
        var checks = new Dictionary<string, object?> { ["Web"] = "正常" };
        checks["Blob"] = await ProbeAsync(async () => await Storage.Backups.GetPropertiesAsync(cancellationToken: ct));
        checks["Table"] = await ProbeAsync(async () => await Storage.ReadAsync("SystemSettings", "SETTINGS", "General", ct));
        checks["Queue"] = await ProbeAsync(async () =>
        {
            checks["QueuePending"] = (await Storage.Jobs.GetPropertiesAsync(ct)).Value.ApproximateMessagesCount;
        });
        if (Equals(checks["Table"], "正常"))
        {
            var probe = await Storage.ReadAsync("SystemSettings", "HEALTH", "Workspace", ct);
            checks["Workspace"] = probe?.GetString("Workspace") ?? "未知";
            checks["Git"] = probe?.GetString("Git") ?? "未知";
            checks["PendingCleanup"] = (await ReadRowsAsync(Storage.Query(JobStore.Jobs, $"CleanupState eq {"Pending"}", ct), ct)).Count;
            checks["Organizations"] = (await ReadRowsAsync(Storage.Query("Organizations", $"PartitionKey eq {"ORG"}", ct), ct))
                .Select(row => new { org = row.GetString("Name"), state = row.GetString("SyncState"), lastSyncUtc = row.GetDateTimeOffset("LastSyncUtc") });
            checks["Services"] = (await ReadRowsAsync(Storage.Query("SystemSettings", $"PartitionKey eq {"HEARTBEAT"}", ct), ct))
                .Select(row => new { name = row.RowKey, lastHeartbeatUtc = row.GetDateTimeOffset("UpdatedUtc"), state = row.GetString("State") });
            checks["SendGrid"] = (await ReadRowsAsync(Storage.Query("AuditLogs",
                    $"PartitionKey ge {"Mail_"} and PartitionKey lt {"Mail`"}", ct), ct))
                .OrderByDescending(row => row.GetDateTimeOffset("EventUtc")).FirstOrDefault()?.GetString("Result") ?? "未知";
        }
        return Json(new { checks, asOfUtc = Now });
    }

    private static async Task<string> ProbeAsync(Func<Task> operation)
    {
        try { await operation(); return "正常"; }
        catch (Exception e) when (e is RequestFailedException or IOException or System.ComponentModel.Win32Exception or UnauthorizedAccessException)
        { return "不可用"; }
    }

    private async Task<IActionResult> SaveAsync(string table, string key, string? tag, CancellationToken ct, Action<TableEntity> update)
    {
        var current = await Storage.ReadAsync(table, "SETTINGS", key, ct);
        if (!ETagMatches(current, tag))
            return Error(409, "ETagConflict");
        await AuditAsync("SettingsEdit", key, ct);
        var row = current ?? BackupStorage.Row("SETTINGS", key, Now);
        update(row);
        row["UpdatedUtc"] = Now;
        if (current is null)
            await Storage[table].AddEntityAsync(row, ct);
        else
            await Storage[table].UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, ct);
        return Json(new { etag = (await Storage.ReadAsync(table, "SETTINGS", key, ct))?.ETag.ToString() });
    }

    private static bool ValidTime(string? time) => TimeOnly.TryParseExact(time, "HH:mm",
        CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    public sealed record SettingsInput<T>(T Settings, string? ETag);
    public sealed record TestMailInput(string[] To, string[] Cc, string[] Bcc, bool Confirmed);
}





