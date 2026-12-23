using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Options;
using AzureDevOpsBackup.Services.Git;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.Extensions.Options;
using System.Text;

namespace AzureDevOpsBackup.Services.Backup;

public sealed class WorkspaceDiagnostics(BackupStorage storage, JobWorkspace workspace,
    IOptions<GitOptions> settings, TimeProvider clock)
{
    public async Task RefreshAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow();
        var previous = await storage.ReadAsync("SystemSettings", "HEALTH", "Workspace", ct);
        if (previous?.GetDateTimeOffset("UpdatedUtc") >= now.AddMinutes(-1))
            return;
        var row = BackupStorage.Row("HEALTH", "Workspace", now);
        var id = Guid.NewGuid().ToString("N");
        row["Workspace"] = "不可用";
        row["Git"] = "未知";
        try
        {
            var directory = await workspace.CreateAsync(id, ct);
            try
            {
                row["Workspace"] = "正常";
                var git = new GitProcess(settings.Value.ExecutablePath, directory);
                var version = Encoding.ASCII.GetString(await git.BytesAsync(["--version"], ct)).Trim();
                if (version.StartsWith("git version ", StringComparison.Ordinal) && version.Length < 120)
                    row["Git"] = version;
            }
            finally { workspace.Delete(id); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            row["Diagnostic"] = e.GetType().Name;
        }
        try
        {
            if (previous is null)
                await storage["SystemSettings"].AddEntityAsync(row, ct);
            else
                await storage["SystemSettings"].UpdateEntityAsync(row, previous.ETag, TableUpdateMode.Replace, ct);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412) { }
    }
}

