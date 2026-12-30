using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Git;
using AzureDevOpsBackup.Services.Storage;
using System.Globalization;
using System.Text.Json;

namespace AzureDevOpsBackup.Services.Backup;

public sealed record BackupTarget(string RepoKey, string OrgKey, string ProjectId, string Organization,
    Guid SourceProjectId, Guid SourceRepoId, string Project, string Repository, string? DefaultRef,
    bool Eligible);

public sealed record JobPaths(string Bundle, string Zip);
public sealed record PublishedPair(string BundleETag, string? ZipETag, long BundleBytes, long ZipBytes, int BranchCount);
public sealed record QueueJob(int V, string RepoKey, string JobId, string BatchId, string Trigger, DateTimeOffset CreatedUtc);

public sealed class JobStore(BackupStorage storage, TimeProvider time)
{
    public const string Jobs = "BackupJobs";
    public const string Histories = "BackupHistories";
    internal static readonly string[] HistoryJobFields = ["TaskName", "Phase", "RequestedBy", "RerunOf"];
    public static bool IsHistoryDeleted(TableEntity row) => row.GetDateTimeOffset("DeletedUtc").HasValue;
    public static bool IsRepositoryDeleted(TableEntity row) => row.GetString("SourceState") == "Deleted";
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static readonly TimeZoneInfo Taipei = TimeZoneInfo.FindSystemTimeZoneById("Asia/Taipei");

    public static bool Eligible(TableEntity org, TableEntity project, TableEntity repo) =>
        !EligibilityReasons(org, project, repo).Any();

    public static IEnumerable<string> EligibilityReasons(TableEntity org, TableEntity project, TableEntity repo)
    {
        if (org.GetBoolean("Enabled") != true)
            yield return "OrganizationDisabled";
        if (project.GetBoolean("Enabled") != true)
            yield return "ProjectDisabled";
        if (project.GetString("SourceState") != "Active")
            yield return "ProjectSourceInactive";
        if (repo.GetString("SourceState") != "Active")
            yield return "RepositorySourceInactive";

        var listed = repo.GetBoolean("Listed");
        switch (project.GetString("SelectionMode"))
        {
            case "Include" when listed != true:
                yield return "NotIncluded";
                break;
            case "Exclude" when listed == true:
                yield return "Excluded";
                break;
            case "Exclude" when listed is null:
                yield return "SelectionUnknown";
                break;
            case "All" or "Include" or "Exclude":
                break;
            default:
                yield return "SelectionUnknown";
                break;
        }
    }

    public async Task<List<BackupTarget>> TargetsAsync(CancellationToken ct)
    {
        var targets = new List<BackupTarget>();
        await foreach (var org in storage.Query("Organizations", $"PartitionKey eq {"ORG"}", ct))
        {
            await foreach (var project in storage.Query("Projects", $"PartitionKey eq {org.RowKey}", ct))
            {
                await foreach (var repo in storage.Query("Repositories", $"PartitionKey eq {project.RowKey}", ct))
                {
                    if (IsRepositoryDeleted(repo))
                        continue;
                    targets.Add(new(repo.RowKey, org.RowKey, project.RowKey, org.GetString("Name")!,
                        Guid.Parse(project.GetString("SourceProjectId")!), Guid.Parse(repo.GetString("SourceRepoId")!),
                        project.GetString("Name")!, repo.GetString("Name")!, repo.GetString("DefaultRef"),
                        Eligible(org, project, repo)));
                }
            }
        }
        return targets;
    }

    public Task LogAsync(TableEntity job, string phase, string level, string message, CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var row = BackupStorage.Row(job.PartitionKey, "LOG_" + Id(job) + "_" +
            BackupStorage.ReverseTime(now) + "_" + Guid.NewGuid().ToString("N"), now);
        row["JobId"] = Id(job);
        row["Phase"] = phase;
        row["EventUtc"] = now;
        row["Level"] = level;
        row["Message"] = message;
        return storage[Jobs].AddEntityAsync(row, ct);
    }

    public Task<TableEntity?> ReadAsync(string repo, string id, CancellationToken ct) =>
        storage.ReadAsync(Jobs, repo, "JOB_" + id, ct);

    public static IAsyncEnumerable<TableEntity> Events(BackupStorage storage, string repoKey, string id, CancellationToken ct)
    {
        var prefix = "LOG_" + id + "_";
        var upper = prefix[..^1] + "`";
        return storage.Query(Jobs, $"PartitionKey eq {repoKey} and RowKey ge {prefix} and RowKey lt {upper}", ct);
    }

    public async Task<(string? Job, bool Conflict)> EnqueueAsync(BackupTarget target, string batch,
        string trigger, string dedupKey, string user, CancellationToken ct, DateTimeOffset? due = null,
        string? rerunOf = null, string? taskName = null, string? taskId = null)
    {
        var repo = target.RepoKey;
        if (await storage.ReadAsync(Jobs, repo, dedupKey, ct) is { } previous)
            return (previous.GetString("JobId"), previous.GetBoolean("Conflict") == true);
        if (!target.Eligible)
            return (null, false);
        var id = Guid.NewGuid().ToString("N");
        var now = time.GetUtcNow();
        var slot = BackupStorage.Row(repo, dedupKey, now);
        slot["JobId"] = id;
        slot["DueUtc"] = due;
        var active = BackupStorage.Row(repo, "ACTIVE", now);
        active["JobId"] = id;
        active["Epoch"] = 0L;
        var row = BackupStorage.Row(repo, "JOB_" + id, now);
        row["BatchId"] = batch;
        if (taskName is not null)
            row["TaskName"] = taskName;
        if (taskId is not null)
            row["TaskId"] = taskId;
        row["Trigger"] = trigger;
        row["SlotKey"] = due.HasValue ? dedupKey : null;
        row["RequestedBy"] = user;
        row["CreatedUtc"] = now;
        row["Status"] = "Pending";
        row["Phase"] = "Init";
        row["Epoch"] = 0L;
        row["DispatchState"] = "Pending";
        row["CancelRequested"] = false;
        row["CleanupState"] = "None";
        row["PathsJson"] = JsonSerializer.Serialize(Paths(target, id, now), Json);
        row["SettingsJson"] = JsonSerializer.Serialize(target, Json);
        row["RerunOf"] = rerunOf;
        try
        {
            await storage[Jobs].SubmitTransactionAsync([new(TableTransactionActionType.Add, active),
                new(TableTransactionActionType.Add, row), new(TableTransactionActionType.Add, slot)], ct);
            return (id, false);
        }
        catch (RequestFailedException e) when (e.Status == 409)
        {
            if (await storage.ReadAsync(Jobs, repo, dedupKey, ct) is { } existing)
                return (existing.GetString("JobId"), existing.GetBoolean("Conflict") == true);
            slot.Remove("JobId");
            slot["Conflict"] = true;
            try
            {
                await storage[Jobs].AddEntityAsync(slot, ct);
                return (null, true);
            }
            catch (RequestFailedException conflict) when (conflict.Status == 409)
            {
                var existingDecision = await storage.ReadAsync(Jobs, repo, dedupKey, ct);
                return (existingDecision?.GetString("JobId"), existingDecision?.GetBoolean("Conflict") == true);
            }
        }
    }

    public async Task<TableEntity?> ClaimAsync(TableEntity row, string owner, CancellationToken ct)
    {
        var active = await storage.ReadAsync(Jobs, row.PartitionKey, "ACTIVE", ct);
        if (active?.GetString("JobId") != Id(row) || row.GetString("Status") != "Pending")
            return null;
        var now = time.GetUtcNow();
        var epoch = row.GetInt64("Epoch")!.Value + 1;
        row["Status"] = "Running";
        row["Epoch"] = active["Epoch"] = epoch;
        row["StartedUtc"] = row["HeartbeatUtc"] = row["UpdatedUtc"] = active["UpdatedUtc"] = now;
        row["Owner"] = owner;
        try
        {
            await storage[Jobs].SubmitTransactionAsync([
                new(TableTransactionActionType.UpdateReplace, row, row.ETag),
                new(TableTransactionActionType.UpdateReplace, active, active.ETag)], ct);
            return await ReadAsync(row.PartitionKey, Id(row), ct);
        }
        catch (RequestFailedException e) when (e.Status is 404 or 412) { return null; }
    }

    public async Task<bool> ChangeRunningAsync(TableEntity claim, Action<TableEntity> change, CancellationToken ct)
    {
        while (true)
        {
            var row = await ReadAsync(claim.PartitionKey, Id(claim), ct);
            if (!Owns(claim, row) || row!.GetBoolean("CancelRequested") == true)
                return false;
            change(row);
            row["UpdatedUtc"] = time.GetUtcNow();
            try
            {
                await storage[Jobs].UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, ct);
                return true;
            }
            catch (RequestFailedException e) when (e.Status == 412) { }
        }
    }

    public async Task FinishAsync(TableEntity claim, string state, string? error, PublishedPair? pair,
        bool cleanupPending, CancellationToken ct, string? errorDetail = null)
    {
        while (true)
        {
            var row = await ReadAsync(claim.PartitionKey, Id(claim), ct);
            if (row is null || !Owns(claim, row) && !(claim.GetString("Status") == "Pending" &&
                    row.GetString("Status") == "Pending" && state == "Cancelled"))
                return;
            if (row.GetBoolean("CancelRequested") == true)
                state = "Cancelled";
            if (state != "Completed")
                pair = null;
            var active = await storage.ReadAsync(Jobs, claim.PartitionKey, "ACTIVE", ct);
            if (active?.GetString("JobId") != Id(claim))
                throw new InvalidOperationException("ActiveJobMismatch");
            var now = time.GetUtcNow();
            row["Status"] = state;
            row["ErrorCode"] = state == "Cancelled" ? null : error;
            row["ErrorDetail"] = state == "Failed" ? errorDetail : null;
            row["EndedUtc"] = row["UpdatedUtc"] = now;
            row["CleanupState"] = cleanupPending || state == "Cancelled" && claim.GetString("Status") == "Running"
                ? "Pending" : "None";
            var evt = BackupStorage.Row(row.PartitionKey, "OUT_" + Id(row), now);
            evt["JobId"] = Id(row);
            evt["State"] = "Pending";
            evt["Notify"] = state is "Failed" or "Timeout" or "Interrupted";
            evt["PairJson"] = pair is null ? null : JsonSerializer.Serialize(pair, Json);
            try
            {
                await storage[Jobs].SubmitTransactionAsync([
                    new(TableTransactionActionType.UpdateReplace, row, row.ETag),
                    new(TableTransactionActionType.Delete, active, active.ETag),
                    new(TableTransactionActionType.Add, evt)], ct);
                return;
            }
            catch (RequestFailedException e) when (e.Status is 404 or 412) { }
        }
    }

    public async Task<bool> CancelAsync(TableEntity row, CancellationToken ct)
    {
        if (row.GetString("Status") == "Pending")
        {
            await FinishAsync(row, "Cancelled", null, null, false, ct);
            row = await ReadAsync(row.PartitionKey, Id(row), ct) ?? row;
            if (row.GetString("Status") == "Cancelled")
                return true;
        }
        if (row.GetString("Status") != "Running")
            return false;
        row["CancelRequested"] = true;
        row["UpdatedUtc"] = time.GetUtcNow();
        await storage[Jobs].UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, ct);
        return true;
    }

    public async Task ProjectAsync(TableEntity evt, CancellationToken ct)
    {
        var row = await ReadAsync(evt.PartitionKey, evt.GetString("JobId")!, ct);
        if (row is null || evt.GetString("State") == "Projected")
            return;
        var now = time.GetUtcNow();
        var ended = row.GetDateTimeOffset("EndedUtc")!.Value;
        var history = BackupStorage.Row(BackupStorage.Month(ended),
            "H_" + BackupStorage.ReverseTime(ended) + "_" + Id(row), now);
        var target = Target(row);
        var publication = evt.GetString("PairJson") is { } json ? JsonSerializer.Deserialize<PublishedPair>(json, Json) : null;
        history["R"] = row.PartitionKey;
        history["OrgKey"] = target.OrgKey;
        history["ProjectId"] = target.ProjectId;
        history["NamesJson"] = row.GetString("SettingsJson");
        foreach (var key in HistoryJobFields.Concat(["BatchId", "Status", "Trigger", "StartedUtc", "EndedUtc", "ErrorCode", "ErrorDetail"]))
            history[key] = row.TryGetValue(key, out var value) ? value : null;
        history["DurationMs"] = row.GetDateTimeOffset("StartedUtc") is { } start ? (long)(ended - start).TotalMilliseconds : 0L;
        history["BranchCount"] = publication?.BranchCount ?? 0;
        history["BundleBytes"] = publication?.BundleBytes ?? 0;
        history["ZipBytes"] = publication?.ZipBytes ?? 0;
        history["JobId"] = Id(row);
        try { await storage[Histories].AddEntityAsync(history, ct); }
        catch (RequestFailedException e) when (e.Status == 409) { }
        if (publication is not null)
        {
            var paths = PathSnapshot(row);
            var index = BackupStorage.Row("FILES_" + row.PartitionKey, Id(row), now);
            index["NamesJson"] = row.GetString("SettingsJson");
            index["CreatedUtc"] = row.GetDateTimeOffset("CreatedUtc");
            index["BundlePath"] = paths.Bundle;
            index["ZipPath"] = publication.ZipETag is not null ? paths.Zip : null;
            index["BundleETag"] = publication.BundleETag;
            index["ZipETag"] = publication.ZipETag;
            index["BundleBytes"] = publication.BundleBytes;
            index["ZipBytes"] = publication.ZipBytes;
            index["BundleExistsState"] = "Exists";
            index["ZipExistsState"] = publication.ZipETag is not null ? "Exists" : "NotBackedUp";
            index["CheckedUtc"] = now;
            try { await storage[Histories].AddEntityAsync(index, ct); }
            catch (RequestFailedException e) when (e.Status == 409) { }
        }
        if (publication is not null &&
            await storage.ReadAsync("Repositories", target.ProjectId, row.PartitionKey, ct) is { } repo &&
            (repo.GetDateTimeOffset("LastSuccessUtc") is not { } last || last < ended))
        {
            repo["LastSuccessUtc"] = ended;
            repo["UpdatedUtc"] = now;
            await storage["Repositories"].UpdateEntityAsync(repo, repo.ETag, TableUpdateMode.Replace, ct);
        }
        evt["State"] = "Projected";
        evt["UpdatedUtc"] = now;
        await storage[Jobs].UpdateEntityAsync(evt, evt.ETag, TableUpdateMode.Replace, ct);
    }

    public static BackupTarget Target(TableEntity row) =>
        JsonSerializer.Deserialize<BackupTarget>(row.GetString("SettingsJson")!, Json)!;

    public static JobPaths PathSnapshot(TableEntity row) =>
        JsonSerializer.Deserialize<JobPaths>(row.GetString("PathsJson")!, Json)!;

    public static bool Owns(TableEntity claim, TableEntity? row) =>
        row?.GetString("Status") == "Running" && row.GetInt64("Epoch") == claim.GetInt64("Epoch") &&
        row.GetString("Owner") == claim.GetString("Owner");

    public static string Id(TableEntity row) => row.RowKey[4..];

    public static JobPaths Paths(BackupTarget target, string id, DateTimeOffset created)
    {
        var when = TimeZoneInfo.ConvertTime(created, Taipei);
        static string Segment(string name)
        {
            var encoded = GitArtifacts.EncodeSegment(name);
            return encoded.Length <= 120 ? encoded : encoded[..120] + "~" + BackupStorage.Key(name);
        }
        var repo = Segment(target.Repository);
        var path = $"{Segment(target.Organization)}/{Segment(target.Project)}/{repo}/" +
            when.ToString("yyyy/MM/dd", CultureInfo.InvariantCulture) + "/" +
            $"{repo}_{when.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture)}_{id}";
        return new(path + ".bundle", path + ".zip");
    }
}



