using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AzureDevOpsBackup.Controllers;

public sealed class ArchiveController(BackupStorage storage, TimeProvider clock, BackupBlobs blobs, SystemConfiguration configuration)
    : ManagementController(storage, clock)
{
    [HttpGet("/api/history")]
    public async Task<IActionResult> History([FromQuery] HistoryFilter filter, string? cursor, CancellationToken ct, int pageSize = 10)
    {
        var rows = await HistoryRowsAsync(filter, ct);
        return Page(rows.Select(Present), cursor, pageSize, rows.Count());
    }

    [HttpGet("/api/history/{id}")]
    public async Task<IActionResult> HistoryDetail(string id, DateTimeOffset? endedUtc, CancellationToken ct)
    {
        if (!Id(id) || endedUtc is not { } ended)
            return Error(400, "InvalidIdentifier");
        var row = await ReadHistoryAsync(id, ended, ct);
        if (row is null || JobStore.IsHistoryDeleted(row))
            return Error(404, "HistoryMissing");

        var repoKey = row.GetString("R")!;
        var output = (Dictionary<string, object?>)Present(row);
        if (await Storage.ReadAsync(JobStore.Jobs, repoKey, "JOB_" + id, ct) is { } job)
            foreach (var field in JobStore.HistoryJobFields)
                if (!output.ContainsKey(field) && job.TryGetValue(field, out var value))
                    output[field] = value;
        output["details"] = (await ReadRowsAsync(JobStore.Events(Storage, repoKey, id, ct), ct)).Select(Present);
        return Json(output);
    }

    private Task<TableEntity?> ReadHistoryAsync(string id, DateTimeOffset ended, CancellationToken ct) =>
        Storage.ReadAsync(JobStore.Histories, BackupStorage.Month(ended), "H_" + BackupStorage.ReverseTime(ended) + "_" + id, ct);

    [HttpPost("/api/history/{id}/delete")]
    public async Task<IActionResult> DeleteHistory(string id, [FromBody] DeleteHistoryInput input, CancellationToken ct)
    {
        if (!Id(id) || input.EndedUtc is not { } ended)
            return Error(400, "InvalidIdentifier");
        var row = await ReadHistoryAsync(id, ended, ct);
        if (row is null)
            return Error(404, "HistoryMissing");
        if (JobStore.IsHistoryDeleted(row))
            return Ok();

        await AuditAsync("DeleteBackupHistory", id, ct, row.GetString("R"));
        var marker = new TableEntity(row.PartitionKey, row.RowKey) { ["DeletedUtc"] = Now };
        try
        {
            await Storage[JobStore.Histories].UpdateEntityAsync(marker, row.ETag, TableUpdateMode.Merge, ct);
        }
        catch (RequestFailedException e) when (e.Status is 404 or 412)
        {
            return Error(409, "ETagConflict");
        }
        return Ok();
    }

    [HttpGet("/api/history/export")]
    public async Task Export([FromQuery] HistoryFilter filter, CancellationToken ct)
    {
        var entries = await HistoryRowsAsync(filter, ct);
        Response.ContentType = "text/csv; charset=utf-8";
        Response.Headers.ContentDisposition = "attachment; filename=backup-history.csv";
        await Response.Body.WriteAsync(Encoding.UTF8.GetPreamble(), ct);
        await Response.WriteAsync("組織,專案,儲存庫,終止時間 UTC,狀態,觸發,Bundle 容量（KB）,ZIP 容量（KB）\r\n", ct);

        static string? Kilobytes(long? bytes) => (bytes / 1_000m)?.ToString("0.###", CultureInfo.InvariantCulture);

        foreach (var entry in entries)
        {
            var names = JsonSerializer.Deserialize<BackupTarget>(entry.GetString("NamesJson")!, JobStore.Json);
            var values = new[] { names?.Organization, names?.Project, names?.Repository,
                entry.GetDateTimeOffset("EndedUtc")?.ToString("O"), entry.GetString("Status"), entry.GetString("Trigger"),
                Kilobytes(entry.GetInt64("BundleBytes")), Kilobytes(entry.GetInt64("ZipBytes")) };
            await Response.WriteAsync(string.Join(',', values.Select(CsvField)) + "\r\n", ct);
        }
    }

    public static string CsvField(string? field)
    {
        field ??= "";
        if (field.Length > 0 && ("=+-@\t\r\n".Contains(field[0]) ||
                field.TrimStart().Length > 0 && "=+-@".Contains(field.TrimStart()[0])))
            field = "'" + field;
        return "\"" + field.Replace("\"", "\"\"") + "\"";
    }

    [HttpGet("/api/files")]
    public async Task<IActionResult> Files(string? repoKey, string? cursor, CancellationToken ct, int pageSize = 10,
        string? sort = null, string? direction = null, string? orgKey = null, string? projectId = null)
    {
        if (new[] { repoKey, orgKey, projectId }.Any(id => id is not null && !Id(id)))
            return Error(400, "InvalidIdentifier");
        var rows = repoKey is null
            ? Storage.Query(JobStore.Histories, $"PartitionKey ge {"FILES_"} and PartitionKey lt {"FILES`"}", ct)
            : Storage.Query(JobStore.Histories, $"PartitionKey eq {"FILES_" + repoKey}", ct);
        var available = await ReadRowsAsync(rows, ct);
        var sources = available.DistinctBy(row => row.PartitionKey)
            .ToDictionary(row => row.PartitionKey, HistoryNames, StringComparer.Ordinal);
        var results = available.Where(row =>
            (orgKey is null || sources[row.PartitionKey]?.OrgKey == orgKey) &&
            (projectId is null || sources[row.PartitionKey]?.ProjectId == projectId)).ToArray();
        var ordered = SortRows(results, row => sort switch
        {
            "repository" => HistoryNames(row)?.Repository,
            "BundleBytes" or "BundleExistsState" or "ZipBytes" or "ZipExistsState" => Column(row, sort),
            _ => row.GetDateTimeOffset("CreatedUtc")
        }, sort is null || direction == "desc").ThenBy(row => row.PartitionKey, StringComparer.Ordinal)
            .ThenBy(row => row.RowKey, StringComparer.Ordinal);
        return Page(ordered.Select(Present), cursor, pageSize, results.Length);
    }

    [HttpPost("/api/files/{id}/sas")]
    public async Task<IActionResult> Sas(string id, [FromBody] SasInput input, CancellationToken ct)
    {
        if (!Id(id) || !Id(input.RepoKey) || input.Kind is not ("bundle" or "zip"))
            return Error(400, "InvalidDownload");
        if (await Storage.ReadAsync(JobStore.Histories, "FILES_" + input.RepoKey, id, ct) is not { } index)
            return Error(404, "BackupFileMissing");
        var job = await Storage.ReadAsync(JobStore.Jobs, input.RepoKey, "JOB_" + id, ct);
        if (job is not null)
        {
            var evt = await Storage.ReadAsync(JobStore.Jobs, input.RepoKey, "OUT_" + id, ct);
            if (job.GetString("Status") != "Completed" || evt?.GetString("State") != "Projected")
                return Error(409, "PublicationPending");
        }
        var column = input.Kind == "bundle" ? "Bundle" : "Zip";
        if (index.GetString(column + "ExistsState") == "NotBackedUp")
            return Error(404, "BackupFileMissing");
        await AuditAsync("IssueSas", id, ct, input.Kind);
        var expires = Now.AddMinutes((await configuration.GeneralAsync(ct)).SasMinutes);
        Response.Headers.CacheControl = "no-store";
        try
        {
            var sas = await blobs.DownloadAsync(index.GetString(column + "Path")!, input.RepoKey, id, input.Kind, expires, ct);
            return Json(new { url = sas.AbsoluteUri, expiresUtc = expires });
        }
        catch (RequestFailedException e) when (BackupBlobs.Missing(e))
        {
            index[column + "ExistsState"] = "Missing";
            index["CheckedUtc"] = index["UpdatedUtc"] = Now;
            try { await Storage[JobStore.Histories].UpdateEntityAsync(index, index.ETag, TableUpdateMode.Replace, ct); }
            catch (RequestFailedException conflict) when (conflict.Status is 404 or 412) { }
            return Error(410, "BlobExpired");
        }
    }

    private async Task<IEnumerable<TableEntity>> HistoryRowsAsync(HistoryFilter filter, CancellationToken ct)
    {
        var end = filter.ToUtc ?? Now;
        var localEnd = TimeZoneInfo.ConvertTime(end, JobStore.Taipei);
        var start = filter.FromUtc ?? new DateTimeOffset(localEnd.Date.AddDays(-6), localEnd.Offset).ToUniversalTime();
        if (start >= end || end - start > TimeSpan.FromDays(366) ||
            new[] { filter.OrgKey, filter.ProjectId, filter.RepoKey }.Any(id => id is not null && !Id(id)))
            throw new ArgumentException("InvalidHistoryFilter");
        var result = new List<TableEntity>();
        var min = BackupStorage.Month(start);
        var max = BackupStorage.Month(end);
        await foreach (var row in Storage.Query(JobStore.Histories,
            $"PartitionKey ge {min} and PartitionKey le {max} and EndedUtc ge {start} and EndedUtc le {end}", ct))
        {
            if (JobStore.IsHistoryDeleted(row) ||
                filter.OrgKey is not null && row.GetString("OrgKey") != filter.OrgKey ||
                filter.ProjectId is not null && row.GetString("ProjectId") != filter.ProjectId ||
                filter.RepoKey is not null && row.GetString("R") != filter.RepoKey ||
                filter.Status is not null && row.GetString("Status") != filter.Status ||
                filter.Trigger is not null && row.GetString("Trigger") != filter.Trigger ||
                filter.Keyword is { Length: > 0 } keyword &&
                !(row.GetString("NamesJson") ?? "").Contains(keyword, StringComparison.OrdinalIgnoreCase))
                continue;
            result.Add(row);
        }
        var descending = string.Equals(filter.Direction, "desc", StringComparison.OrdinalIgnoreCase);
        IOrderedEnumerable<TableEntity> Order<T>(Func<TableEntity, T> key, IComparer<T>? comparer = null) => descending
            ? result.OrderByDescending(key, comparer) : result.OrderBy(key, comparer);
        var ordered = filter.Sort switch
        {
            "repository" => Order(row => HistoryNames(row)?.Repository, StringComparer.OrdinalIgnoreCase),
            "project" => Order(row => HistoryNames(row)?.Project, StringComparer.OrdinalIgnoreCase),
            "status" => Order(row => row.GetString("Status"), StringComparer.OrdinalIgnoreCase),
            "trigger" => Order(row => row.GetString("Trigger"), StringComparer.OrdinalIgnoreCase),
            "error" => Order(row => row.GetString("ErrorCode"), StringComparer.OrdinalIgnoreCase),
            "ended" => Order(row => row.GetDateTimeOffset("EndedUtc")),
            _ => result.OrderByDescending(row => row.GetDateTimeOffset("EndedUtc"))
        };
        return ordered.ThenBy(row => row.RowKey, StringComparer.Ordinal).ThenBy(row => row.PartitionKey, StringComparer.Ordinal);
    }

    private static BackupTarget? HistoryNames(TableEntity row) => row.GetString("NamesJson") is { } json
        ? JsonSerializer.Deserialize<BackupTarget>(json, JobStore.Json) : null;

    public sealed record DeleteHistoryInput(DateTimeOffset? EndedUtc);
    public sealed record SasInput(string RepoKey, string Kind);
    public sealed class HistoryFilter
    {
        public string? OrgKey { get; set; }
        public string? ProjectId { get; set; }
        public string? RepoKey { get; set; }
        public string? Status { get; set; }
        public string? Trigger { get; set; }
        public string? Keyword { get; set; }
        public string? Sort { get; set; }
        public string? Direction { get; set; }
        public DateTimeOffset? FromUtc { get; set; }
        public DateTimeOffset? ToUtc { get; set; }
    }
}


