using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc;
using System.Text.Json;

namespace AzureDevOpsBackup.Controllers;

public sealed class JobsController(BackupStorage storage, TimeProvider clock, JobStore jobs, LeaseManager leases)
    : ManagementController(storage, clock)
{
    [HttpGet("/api/jobs")]
    public async Task<IActionResult> List(string? status, string? cursor, CancellationToken ct, int pageSize = 10,
        string? batchId = null, bool activeOnly = false, string? sort = null, string? direction = null)
    {
        if (batchId is not null && !Id(batchId))
            return Error(400, "InvalidBatchId");
        var filter = activeOnly ? Storage.Query(JobStore.Jobs, $"Status eq {"Pending"} or Status eq {"Running"}", ct)
            : Storage.Query(JobStore.Jobs, $"RowKey ge {"JOB_"} and RowKey lt {"JOB`"}", ct);
        var all = (await ReadRowsAsync(filter, ct)).Where(row => !IsDeleted(row) &&
            row.RowKey.StartsWith("JOB_", StringComparison.Ordinal)).ToArray();
        var rows = all.Where(row => (batchId is null || row.GetString("BatchId") == batchId) &&
            (status is null || row.GetString("Status") == status)).ToArray();
        var now = Now;
        var ordered = SortRows(rows, row => sort switch
        {
            "task" => TaskLabel(row), "source" => SourceLabel(row),
            "elapsed" => row.GetDateTimeOffset("StartedUtc") is { } started
                ? Math.Max(0, ((row.GetDateTimeOffset("EndedUtc") ?? now) - started).TotalSeconds) : null,
            "JobId" => row.GetString("JobId") ?? row.RowKey[4..],
            "Status" or "Phase" or "StartedUtc" or "EndedUtc" or "RequestedBy" or "BatchId" or "ErrorCode" => Column(row, sort),
            _ => row.GetDateTimeOffset("CreatedUtc")
        }, sort is null || direction == "desc").ThenBy(row => row.RowKey, StringComparer.Ordinal)
            .ThenBy(row => row.PartitionKey, StringComparer.Ordinal);
        var batches = all.Where(row => row.GetString("BatchId") is { Length: > 0 })
            .GroupBy(row => row.GetString("BatchId")).Select(batch =>
            {
                var first = batch.MinBy(row => row.GetDateTimeOffset("CreatedUtc"))!;
                return new { value = batch.Key, label = TaskLabel(first), time = first.GetDateTimeOffset("CreatedUtc") };
            });
        return Page(ordered.Select(Present), cursor, pageSize, rows.Length, new { batchId = batches });
    }

    private static string TaskLabel(TableEntity row) => row.GetString("TaskName") is { Length: > 0 } task ? task
        : row.GetString("RerunOf") is { Length: > 0 } ? "歷程重跑" : row.GetString("Trigger") switch
        { "Scheduled" => "排程備份", "Manual" => "手動備份", _ => "來源未記錄" };

    private static string SourceLabel(TableEntity row)
    {
        var target = row.GetString("SettingsJson") is { } json ? JsonSerializer.Deserialize<BackupTarget>(json, JobStore.Json) : null;
        return target is null ? row.PartitionKey : $"{target.Organization} / {target.Project} / {target.Repository}";
    }

    [HttpGet("/api/jobs/{id}")]
    public async Task<IActionResult> Detail(string id, string repoKey, CancellationToken ct)
    {
        if (!Id(id) || !Id(repoKey))
            return Error(400, "InvalidIdentifier");
        if (await jobs.ReadAsync(repoKey, id, ct) is not { } row || IsDeleted(row))
            return Error(404, "JobMissing");
        var details = await ReadRowsAsync(JobStore.Events(Storage, repoKey, id, ct), ct);
        var output = (Dictionary<string, object?>)Present(row);
        output["details"] = details.Select(Present);
        return Json(output);
    }

    [HttpGet("/api/jobs/preview")]
    public async Task<IActionResult> Preview(string scope, [FromQuery] string[] ids, CancellationToken ct)
    {
        var targets = Select(await jobs.TargetsAsync(ct), scope, ids);
        return Json(new { eligible = targets.Where(target => target.Eligible), excluded = targets.Where(target => !target.Eligible) });
    }

    [HttpPost("/api/jobs")]
    public Task<IActionResult> Create([FromBody] JobInput input, CancellationToken ct) =>
        RequestJobsAsync(input.RequestId, targets => Select(targets, input.Scope, input.Ids), ct);

    [HttpPost("/api/tasks/{id}/run")]
    public async Task<IActionResult> RunTask(string id, [FromBody] RunTaskInput input, CancellationToken ct)
    {
        if (!Id(id) || !Id(input.RequestId))
            return Error(400, "InvalidIdentifier");
        var row = await Storage.ReadAsync(BackupTask.Table, BackupTask.Partition, id, ct);
        if (row is null || BackupTask.IsDeleted(row))
            return Error(404, "TaskMissing");
        var task = BackupTask.Read(row);
        return await RequestJobsAsync(BackupStorage.Key("task-run", id, input.RequestId),
            targets => targets.Where(task.Scope.Includes), ct, task: task);
    }

    [HttpPost("/api/jobs/{id}/cancel")]
    public async Task<IActionResult> Cancel(string id, [FromBody] JobAction input, CancellationToken ct)
    {
        if (!Id(id) || !Id(input.RepoKey))
            return Error(400, "InvalidIdentifier");
        if (await jobs.ReadAsync(input.RepoKey, id, ct) is not { } row)
            return Error(404, "JobMissing");
        await AuditAsync("Cancel", id, ct);
        return await jobs.CancelAsync(row, ct) ? Accepted() : Error(409, "JobAlreadyEnded");
    }

    [HttpPost("/api/jobs/{id}/rerun")]
    public async Task<IActionResult> Rerun(string id, [FromBody] JobAction input, CancellationToken ct)
    {
        if (!Id(id) || !Id(input.RepoKey))
            return Error(400, "InvalidIdentifier");
        if (await jobs.ReadAsync(input.RepoKey, id, ct) is null &&
            await Storage.ReadAsync(JobStore.Histories, "FILES_" + input.RepoKey, id, ct) is null)
            return Error(404, "JobMissing");
        return await RequestJobsAsync(input.RequestId, targets => Select(targets, "Repository", [input.RepoKey]), ct, rerun: id);
    }

    [HttpPost("/api/jobs/{id}/delete")]
    public async Task<IActionResult> Delete(string id, [FromBody] DeleteJobInput input, CancellationToken ct)
    {
        if (!Id(id) || !Id(input.RepoKey))
            return Error(400, "InvalidIdentifier");
        if (await jobs.ReadAsync(input.RepoKey, id, ct) is not { } row)
            return Error(404, "JobMissing");
        if (IsDeleted(row))
            return Ok();
        if (row.GetDateTimeOffset("EndedUtc") is null)
            return Error(409, "JobNotEnded");

        await AuditAsync("DeleteBackupJob", id, ct, input.RepoKey);
        var marker = new TableEntity(row.PartitionKey, row.RowKey) { ["DeletedUtc"] = Now };
        try
        {
            await Storage[JobStore.Jobs].UpdateEntityAsync(marker, row.ETag, TableUpdateMode.Merge, ct);
        }
        catch (RequestFailedException e) when (e.Status is 404 or 412)
        {
            return Error(409, "ETagConflict");
        }
        return Ok();
    }

    private static bool IsDeleted(TableEntity row) => row.GetDateTimeOffset("DeletedUtc").HasValue;
    public sealed record DeleteJobInput(string RepoKey);

    private async Task<IActionResult> RequestJobsAsync(string requestId,
        Func<List<BackupTarget>, IEnumerable<BackupTarget>> select, CancellationToken ct, string? rerun = null,
        BackupTask? task = null)
    {
        if (!Id(requestId))
            return Error(400, "InvalidRequestId");
        await using var lease = await leases.AcquireAsync("request/" + requestId, ct);
        if (lease is null)
            return Error(503, "RequestUnavailable");
        ct = lease.Token;
        var current = await Storage.ReadAsync(JobStore.Jobs, "REQUESTS", "BATCH_" + requestId, ct);
        if (current?.GetString("ResultJson") is { } receipt)
            return new ContentResult { StatusCode = 202, ContentType = "application/json", Content = receipt };
        var batch = BackupStorage.Key("batch", requestId);
        var targets = await jobs.TargetsAsync(ct);
        var selected = current?.GetString("TargetsJson") is { } selectedJson
            ? JsonSerializer.Deserialize<string[]>(selectedJson, JobStore.Json)!.ToHashSet(StringComparer.Ordinal)
            : select(targets).Select(target => target.RepoKey).ToHashSet(StringComparer.Ordinal);
        if (current is null)
        {
            await AuditAsync(task is not null ? "RunBackupTask" : rerun is null ? "ManualBackup" : "Rerun",
                task?.Id ?? rerun ?? batch, ct);
            var request = BackupStorage.Row("REQUESTS", "BATCH_" + requestId, Now);
            request["TargetsJson"] = JsonSerializer.Serialize(selected, JobStore.Json);
            if (task is not null)
            {
                request["TaskName"] = task.Name;
                request["TaskId"] = task.Id;
            }
            await Storage[JobStore.Jobs].AddEntityAsync(request, ct);
            current = await Storage.ReadAsync(JobStore.Jobs, request.PartitionKey, request.RowKey, ct);
        }
        var results = new List<object>();
        var conflicts = new List<string>();
        var excluded = new List<string>();
        var inventory = targets.ToDictionary(target => target.RepoKey);
        foreach (var key in selected)
        {
            if (!inventory.TryGetValue(key, out var target))
            {
                excluded.Add(key);
                continue;
            }
            var result = await jobs.EnqueueAsync(target, batch, "Manual", "REQ_" + requestId, Operator, ct,
                rerunOf: rerun, taskName: current?.GetString("TaskName"), taskId: current?.GetString("TaskId") ?? task?.Id);
            if (result.Job is { } job)
                results.Add(new { repoKey = key, jobId = job });
            else if (result.Conflict)
                conflicts.Add(key);
            else
                excluded.Add(key);
        }
        var response = new { batchId = batch, accepted = results, conflicts, excluded };
        current!["ResultJson"] = JsonSerializer.Serialize(response, JobStore.Json);
        current["UpdatedUtc"] = Now;
        await Storage[JobStore.Jobs].UpdateEntityAsync(current, current.ETag, TableUpdateMode.Replace, ct);
        return Accepted(response);
    }

    private static List<BackupTarget> Select(List<BackupTarget> targets, string scope, string[] ids)
    {
        if (scope is not ("All" or "Organization" or "Project" or "Repository") ||
            ids is null || ids.Any(id => !Id(id)) || scope != "All" && ids.Length == 0)
            throw new ArgumentException("InvalidJobScope");
        var selected = ids.ToHashSet(StringComparer.Ordinal);
        return targets.Where(target => scope switch
        {
            "All" => true,
            "Organization" => selected.Contains(target.OrgKey),
            "Project" => selected.Contains(target.ProjectId),
            _ => selected.Contains(target.RepoKey)
        }).ToList();
    }

    public sealed record JobInput(string RequestId, string Scope, string[] Ids);
    public sealed record RunTaskInput(string RequestId);
    public sealed record JobAction(string RepoKey, string RequestId);
}


