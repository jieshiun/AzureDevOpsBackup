using AzureDevOpsBackup.Services.Storage;

namespace AzureDevOpsBackup.Services.Backup;

public sealed record GeneralConfiguration(int Concurrency = 2, int TimeoutMinutes = 60, int CatchUpHours = 12,
    int SasMinutes = 15, string SyncTime = "01:00", string CheckTime = "06:00", string PurgeTime = "07:00",
    int StaleHours = 36, int RecordRetentionDays = 365, bool BackupZip = true);

public sealed class SystemConfiguration(BackupStorage storage)
{
    public async Task<GeneralConfiguration> GeneralAsync(CancellationToken ct)
    {
        var row = await storage.ReadAsync("SystemSettings", "SETTINGS", "General", ct);
        if (row is null)
            return new();
        return new(row.GetInt32("Concurrency") ?? 2, row.GetInt32("TimeoutMinutes") ?? 60,
            row.GetInt32("CatchUpHours") ?? 12, row.GetInt32("SasMinutes") ?? 15,
            row.GetString("SyncTime") ?? "01:00", row.GetString("CheckTime") ?? "06:00",
            row.GetString("PurgeTime") ?? "07:00", row.GetInt32("StaleHours") ?? 36,
            row.GetInt32("RecordRetentionDays") is int days && days > 0 ? days : 365, row.GetBoolean("BackupZip") ?? true);
    }
}

