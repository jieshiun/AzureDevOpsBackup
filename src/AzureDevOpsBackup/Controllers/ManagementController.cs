using AzureDevOpsBackup.Services.Authentication;
using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc;
using System.Globalization;

namespace AzureDevOpsBackup.Controllers;

[ApiController]
public abstract class ManagementController(BackupStorage storage, TimeProvider clock) : Controller
{
    protected BackupStorage Storage { get; } = storage;
    protected DateTimeOffset Now => clock.GetUtcNow();
    protected string Operator => User.Identity?.Name ?? "Unknown";

    protected IActionResult Error(int status, string code) => Problem(statusCode: status,
        title: status == 409 ? "資料已變更，請重新讀取。" : "無法完成要求。",
        extensions: new Dictionary<string, object?> { ["code"] = code, ["traceId"] = HttpContext.TraceIdentifier });

    protected async Task AuditAsync(string action, string resource, CancellationToken ct, string? detail = null,
        string result = "Requested")
    {
        await Storage.AuditAsync(Now, action, resource, result,
            HttpContext.TraceIdentifier, ct, Operator, HttpContext.Connection.RemoteIpAddress?.ToString(), detail);
        if (result == "Requested")
            HttpContext.Items[OperationAuditFilter.AuditKey] = new AuditOperation(action, resource);
        else
            HttpContext.Items.Remove(OperationAuditFilter.AuditKey);
    }

    protected static bool Id(string? id) => Guid.TryParseExact(id, "N", out _);
    protected static bool ETagMatches(TableEntity? row, string? value) =>
        row is null ? string.IsNullOrEmpty(value) : !string.IsNullOrEmpty(value) && row.ETag.ToString() == value;

    protected static object Present(TableEntity row)
    {
        var fields = new Dictionary<string, object?>(row, StringComparer.Ordinal)
        {
            ["partitionKey"] = row.PartitionKey, ["rowKey"] = row.RowKey, ["etag"] = row.ETag.ToString()
        };
        return fields;
    }

    protected IActionResult Page<T>(IEnumerable<T> rows, string? cursor, int pageSize, int? totalCount = null, object? filters = null)
    {
        pageSize = Math.Clamp(pageSize, 1, 100);
        var offset = 0;
        if (cursor is not null && (!int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out offset) || offset > int.MaxValue - 100))
            return Error(400, "InvalidCursor");
        var results = rows.Skip(offset).Take(pageSize + 1).ToArray();
        var items = results.Take(pageSize);
        var nextCursor = results.Length > pageSize ? (offset + pageSize).ToString(CultureInfo.InvariantCulture) : null;
        var asOfUtc = Now;
        if (filters is not null) return Json(new { items, nextCursor, asOfUtc, totalCount, filters });
        return totalCount.HasValue ? Json(new { items, nextCursor, asOfUtc, totalCount })
            : Json(new { items, nextCursor, asOfUtc });
    }

    private static readonly IComparer<IComparable?> ColumnComparer = Comparer<IComparable?>.Create((left, right) =>
        left is string a && right is string b ? StringComparer.OrdinalIgnoreCase.Compare(a, b) :
        left is null ? (right is null ? 0 : -1) : right is null ? 1 : left.CompareTo(right));

    protected static IOrderedEnumerable<T> SortRows<T>(IEnumerable<T> rows, Func<T, IComparable?> key, bool descending) =>
        descending ? rows.OrderByDescending(key, ColumnComparer) : rows.OrderBy(key, ColumnComparer);

    protected static IComparable? Column(TableEntity row, string key) =>
        row.TryGetValue(key, out var value) ? value switch
        {
            int number => (long)number,
            DateTime time => new DateTimeOffset(time.ToUniversalTime()),
            _ => value as IComparable
        } : null;

    protected static async Task<List<TableEntity>> ReadRowsAsync(IAsyncEnumerable<TableEntity> rows, CancellationToken ct)
    {
        var result = new List<TableEntity>();
        await foreach (var row in rows.WithCancellation(ct))
            result.Add(row);
        return result;
    }
}



