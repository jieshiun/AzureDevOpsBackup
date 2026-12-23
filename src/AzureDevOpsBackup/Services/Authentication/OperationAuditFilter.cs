using Azure;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.AspNetCore.Mvc.Infrastructure;

namespace AzureDevOpsBackup.Services.Authentication;

public sealed record AuditOperation(string Action, string Resource);

public sealed class OperationAuditFilter(BackupStorage storage, TimeProvider clock, ILogger<OperationAuditFilter> logger)
    : IAsyncActionFilter
{
    public static readonly object AuditKey = new();

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var result = await next();
        var http = result.HttpContext;
        if (!http.Items.TryGetValue(AuditKey, out var value) || value is not AuditOperation operation)
            return;
        var status = (result.Result as IStatusCodeActionResult)?.StatusCode ?? 200;
        var outcome = result.Exception is not null ? "Failed" : status < 400 ? "Succeeded" : "Rejected";
        try
        {
            await storage.AuditAsync(clock.GetUtcNow(), operation.Action, operation.Resource, outcome,
                http.TraceIdentifier, http.RequestAborted, http.User.Identity?.Name ?? "Unknown",
                http.Connection.RemoteIpAddress?.ToString());
        }
        catch (RequestFailedException error)
        {
            logger.LogWarning("操作結果稽核寫入失敗，HTTP {Status}，追蹤 {TraceId}", error.Status, http.TraceIdentifier);
        }
    }
}

