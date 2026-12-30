using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Storage;
using System.Globalization;

namespace AzureDevOpsBackup.Services.Backup;

public sealed class Maintenance(BackupStorage storage, JobStore jobs, BackupWorker worker,
    LeaseManager leases, SystemConfiguration settings, WorkspaceDiagnostics diagnostics, TimeProvider clock, ILogger<Maintenance> logger)
{
    private static readonly DateTimeOffset EarliestTableDate = new(1601, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public async Task ConfirmDeletionAsync(TableEntity repo, CancellationToken ct)
    {
        await using var lease = await leases.AcquireAsync("publish/" + repo.RowKey, ct);
        if (lease is null)
            throw new OperationCanceledException(ct);
        if (repo.GetString("SourceState") != "Missing")
            throw new InvalidOperationException("DeletionConfirmationRequiresMissing");
        await CancelActiveAsync(repo.RowKey, lease.Token);
        var now = clock.GetUtcNow();
        repo["SourceState"] = "Deleted";
        repo["DeletedUtc"] = repo["UpdatedUtc"] = now;
        await storage["Repositories"].UpdateEntityAsync(repo, repo.ETag, TableUpdateMode.Replace, lease.Token);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await using var lease = await leases.TryAcquireAsync("maintenance", ct);
        if (lease is null)
            return;
        var token = lease.Token;
        var now = clock.GetUtcNow();
        await diagnostics.RefreshAsync(token);
        await foreach (var evt in storage.Query(JobStore.Jobs, $"State eq {"Pending"}", token))
            await AttemptAsync(() => jobs.ProjectAsync(evt, token));

        await foreach (var running in storage.Query(JobStore.Jobs, $"Status eq {"Running"} and HeartbeatUtc lt {now.AddSeconds(-80)}", token))
        {
            await using var repoLease = await leases.TryAcquireAsync("execute/" + running.PartitionKey, token);
            if (repoLease is null)
                continue;
            var row = await jobs.ReadAsync(running.PartitionKey, JobStore.Id(running), repoLease.Token);
            if (JobStore.Owns(running, row) && row!.GetDateTimeOffset("HeartbeatUtc") < now.AddSeconds(-80))
                await jobs.FinishAsync(row, "Interrupted", "WorkerHeartbeatLost", null, true, repoLease.Token);
        }

        await foreach (var row in storage.Query(JobStore.Jobs, $"CleanupState eq {"Pending"}", token))
        {
            await using var repoLease = await leases.TryAcquireAsync("execute/" + row.PartitionKey, token);
            if (repoLease is not null)
                await AttemptAsync(() => worker.CleanAsync(row, repoLease.Token));
        }
        var configuration = await settings.GeneralAsync(token);
        var cutoff = now.AddDays(-Math.Min(configuration.RecordRetentionDays, (now - EarliestTableDate).Days));
        var local = TimeZoneInfo.ConvertTime(now, JobStore.Taipei);
        var minute = local.ToString("HH:mm", CultureInfo.InvariantCulture);
        if (string.CompareOrdinal(minute, configuration.CheckTime) >= 0)
            await OnceAsync("Reconcile", local, () => ReconcileAsync(cutoff, token), token);
        if (string.CompareOrdinal(minute, configuration.PurgeTime) >= 0)
            await OnceAsync("Purge", local, () => PurgeAsync(cutoff, token), token);
    }

    private async Task CancelActiveAsync(string repo, CancellationToken ct)
    {
        if (await storage.ReadAsync(JobStore.Jobs, repo, "ACTIVE", ct) is { } active &&
            await jobs.ReadAsync(repo, active.GetString("JobId")!, ct) is { } row)
            await jobs.CancelAsync(row, ct);
    }

    private async Task ReconcileAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await foreach (var index in storage.Query(JobStore.Histories,
            $"PartitionKey ge {"FILES_"} and PartitionKey lt {"FILES`"}", ct))
        {
            foreach (var kind in new[] { "Bundle", "Zip" })
            {
                try
                {
                    if (index.GetString(kind + "ExistsState") == "NotBackedUp")
                        continue;
                    await storage.Backups.GetBlobClient(index.GetString(kind + "Path")).GetPropertiesAsync(cancellationToken: ct);
                    index[kind + "ExistsState"] = "Exists";
                }
                catch (RequestFailedException e)
                {
                    index[kind + "ExistsState"] = BackupBlobs.Missing(e) ? "Missing" : "Unknown";
                }
            }
            index["CheckedUtc"] = index["UpdatedUtc"] = clock.GetUtcNow();
            if (index.GetString("BundleExistsState") == "Missing" && (index.GetString("ZipExistsState") is "Missing" or "NotBackedUp") &&
                index.GetDateTimeOffset("CreatedUtc") < cutoff)
                await storage[JobStore.Histories].DeleteEntityAsync(index.PartitionKey, index.RowKey, index.ETag, ct);
            else
                await storage[JobStore.Histories].UpdateEntityAsync(index, index.ETag, TableUpdateMode.Replace, ct);
        }
    }

    private async Task PurgeAsync(DateTimeOffset cutoff, CancellationToken ct)
    {
        await foreach (var row in storage.Query(JobStore.Jobs, $"EndedUtc lt {cutoff}", ct))
        {
            var id = JobStore.Id(row);
            var evt = await storage.ReadAsync(JobStore.Jobs, row.PartitionKey, "OUT_" + id, ct);
            if (row.GetString("CleanupState") != "None" || evt?.GetString("State") != "Projected" ||
                evt.GetBoolean("Notify") == true)
                continue;
            var historyMonth = BackupStorage.Month(row.GetDateTimeOffset("EndedUtc")!.Value);
            await storage[JobStore.Histories].DeleteEntityAsync(historyMonth,
                "H_" + BackupStorage.ReverseTime(row.GetDateTimeOffset("EndedUtc")!.Value) + "_" + id,
                cancellationToken: ct);
            var prefix = "LOG_" + id + "_";
            var upper = prefix[..^1] + "`";
            await foreach (var detail in storage.Query(JobStore.Jobs,
                $"PartitionKey eq {row.PartitionKey} and RowKey ge {prefix} and RowKey lt {upper}", ct))
                await storage[JobStore.Jobs].DeleteEntityAsync(detail.PartitionKey, detail.RowKey, detail.ETag, ct);
            await storage[JobStore.Jobs].SubmitTransactionAsync([
                new(TableTransactionActionType.Delete, row, row.ETag),
                new(TableTransactionActionType.Delete, evt, evt.ETag)], ct);
        }
        foreach (var (start, end) in new[] { ("REQ_", "REQ`"), ("SLOT_", "SLOT`"), ("BATCH_", "BATCH`") })
            await foreach (var decision in storage.Query(JobStore.Jobs,
                $"RowKey ge {start} and RowKey lt {end} and UpdatedUtc lt {cutoff}", ct))
                await storage[JobStore.Jobs].DeleteEntityAsync(decision.PartitionKey, decision.RowKey, decision.ETag, ct);
        await foreach (var row in storage.Query("AuditLogs", $"EventUtc lt {cutoff}", ct))
            await storage["AuditLogs"].DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, ct);
        await foreach (var row in storage.Query("NotificationSettings", $"WindowEndUtc lt {cutoff}", ct))
            await storage["NotificationSettings"].DeleteEntityAsync(row.PartitionKey, row.RowKey, row.ETag, ct);
    }

    private async Task OnceAsync(string task, DateTimeOffset local, Func<Task> operation, CancellationToken ct)
    {
        var key = local.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        if ((await storage.ReadAsync("SystemSettings", "MAINTENANCE", task, ct))?.GetString("Date") == key)
            return;
        await operation();
        var row = BackupStorage.Row("MAINTENANCE", task, clock.GetUtcNow());
        row["Date"] = key;
        await storage["SystemSettings"].UpsertEntityAsync(row, TableUpdateMode.Replace, ct);
    }

    private async Task AttemptAsync(Func<Task> operation)
    {
        try { await operation(); }
        catch (Exception e) when (e is RequestFailedException or IOException or InvalidOperationException)
        {
            logger.LogWarning("維護作業未完成，錯誤類型 {ErrorType}", e.GetType().Name);
        }
    }
}




