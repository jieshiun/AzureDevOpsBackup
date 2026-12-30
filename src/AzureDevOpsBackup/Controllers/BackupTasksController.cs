using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text.Json;

namespace AzureDevOpsBackup.Controllers;

public sealed class BackupTasksController(BackupStorage storage, TimeProvider clock, LeaseManager leases)
    : ManagementController(storage, clock)
{
    [HttpGet("/api/tasks")]
    public async Task<IActionResult> List(string? cursor, CancellationToken ct, int pageSize = 10,
        string? sort = null, string? direction = null)
    {
        var rows = await ReadRowsAsync(Storage.Query(BackupTask.Table, $"PartitionKey eq {BackupTask.Partition}", ct), ct);
        var runs = await ReadRowsAsync(Storage.Query(JobStore.Jobs,
            $"RowKey ge {"JOB_"} and RowKey lt {"JOB`"}", ct), ct);
        var durations = TaskRunDuration.Latest(runs);
        var now = Now;
        var tasks = rows.Where(row => !BackupTask.IsDeleted(row)).Select(BackupTask.Read)
            .Select(task => new { task.Id, task.Name, task.LocalTime, task.Enabled, task.Scope, etag = task.ETag,
                lastDurationMs = durations.GetValueOrDefault(task.Id),
                nextDueUtc = Scheduling.Next(task.Rule, now) }).ToArray();
        var ordered = SortRows(tasks, task => sort switch
        {
            "lastDurationMs" => task.lastDurationMs,
            "scope" => (task.Scope.Organizations.Length + task.Scope.Projects.Length + task.Scope.Repositories.Length),
            "localTime" => task.LocalTime, "enabled" => task.Enabled, "nextDueUtc" => task.nextDueUtc,
            _ => task.Name
        }, direction == "desc").ThenBy(task => task.Id, StringComparer.Ordinal);
        return Page(ordered, cursor, pageSize, tasks.Length);
    }

    [HttpPost("/api/tasks/{id}")]
    public async Task<IActionResult> Save(string id, [FromBody] TaskInput input, CancellationToken ct)
    {
        var name = input.Name?.Trim();
        if (!Id(id) || string.IsNullOrEmpty(name) || name.Length > 100 ||
            !TimeOnly.TryParseExact(input.LocalTime, "HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out _) ||
            input.Scope is not { Organizations: not null, Projects: not null, Repositories: not null } scope)
            return Error(400, "InvalidTask");
        var keys = scope.Organizations.Concat(scope.Projects).Concat(scope.Repositories).ToArray();
        if (keys.Length is < 1 or > 350 || keys.Any(key => !Id(key)))
            return Error(400, "InvalidTaskScope");

        await using var lease = await leases.AcquireAsync("schedule", ct);
        if (lease is null)
            return Error(503, "ScheduleUnavailable");
        ct = lease.Token;
        var existing = await Storage.ReadAsync(BackupTask.Table, BackupTask.Partition, id, ct);
        if (existing is not null && BackupTask.IsDeleted(existing))
            return Error(404, "TaskMissing");
        var scopeJson = JsonSerializer.Serialize(new TaskScope(Normalize(scope.Organizations),
            Normalize(scope.Projects), Normalize(scope.Repositories)), JobStore.Json);
        if (!ETagMatches(existing, input.ETag))
        {
            if (existing is not null && string.IsNullOrEmpty(input.ETag) &&
                existing.GetString("Name") == name && existing.GetString("LocalTime") == input.LocalTime &&
                existing.GetBoolean("Enabled") == input.Enabled && existing.GetString("ScopeJson") == scopeJson)
                return Ok();
            return Error(409, "ETagConflict");
        }

        await AuditAsync("SaveBackupTask", id, ct, name);
        var row = BackupStorage.Row(BackupTask.Partition, id, Now);
        row["Name"] = name;
        row["LocalTime"] = input.LocalTime;
        row["Enabled"] = input.Enabled;
        row["ScopeJson"] = scopeJson;
        var scheduleChanged = existing is null || existing.GetString("LocalTime") != input.LocalTime ||
            existing.GetString("ScopeJson") != scopeJson || existing.GetBoolean("Enabled") != input.Enabled;
        row["EffectiveFromUtc"] = scheduleChanged ? Now : existing!.GetDateTimeOffset("EffectiveFromUtc");
        try
        {
            if (existing is null)
                await Storage[BackupTask.Table].AddEntityAsync(row, ct);
            else
                await Storage[BackupTask.Table].UpdateEntityAsync(row, existing.ETag, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412)
        {
            return Error(409, "ETagConflict");
        }
        return Ok();
    }

    [HttpPost("/api/tasks/{id}/delete")]
    public async Task<IActionResult> Delete(string id, [FromBody] DeleteTaskInput input, CancellationToken ct)
    {
        if (!Id(id) || string.IsNullOrEmpty(input.ETag))
            return Error(400, "InvalidTask");

        await using var lease = await leases.AcquireAsync("schedule", ct);
        if (lease is null)
            return Error(503, "ScheduleUnavailable");
        ct = lease.Token;
        var existing = await Storage.ReadAsync(BackupTask.Table, BackupTask.Partition, id, ct);
        if (existing is null)
            return Error(404, "TaskMissing");
        if (BackupTask.IsDeleted(existing))
            return Ok();
        if (!ETagMatches(existing, input.ETag))
            return Error(409, "ETagConflict");

        await AuditAsync("DeleteBackupTask", id, ct, existing.GetString("Name"));
        existing["DeletedUtc"] = existing["UpdatedUtc"] = Now;
        existing["Enabled"] = false;
        try
        {
            await Storage[BackupTask.Table].UpdateEntityAsync(existing, existing.ETag, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException e) when (e.Status == 412)
        {
            return Error(409, "ETagConflict");
        }
        return Ok();
    }

    private static string[] Normalize(string[] keys) => keys.Select(key => key.ToLowerInvariant())
        .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public sealed record TaskInput(string Name, string LocalTime, bool Enabled, TaskScope Scope, string? ETag);
    public sealed record DeleteTaskInput(string ETag);
}
