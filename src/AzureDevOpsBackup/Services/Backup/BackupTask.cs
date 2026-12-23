using Azure.Data.Tables;
using System.Text.Json;

namespace AzureDevOpsBackup.Services.Backup;

public sealed record TaskScope(string[] Organizations, string[] Projects, string[] Repositories)
{
    public bool Includes(BackupTarget target) =>
        Organizations.Contains(target.OrgKey, StringComparer.Ordinal) ||
        Projects.Contains(target.ProjectId, StringComparer.Ordinal) ||
        Repositories.Contains(target.RepoKey, StringComparer.Ordinal);
}

public sealed record BackupTask(string Id, string Name, string LocalTime, bool Enabled, TaskScope Scope,
    DateTimeOffset EffectiveFrom, string ETag)
{
    public const string Table = "BackupSchedules";
    public const string Partition = "TASK";
    public ScheduleRule Rule => new(Enabled ? "Daily" : "Off", LocalTime, EffectiveFrom, Id);

    public static bool IsDeleted(TableEntity row) => row.GetDateTimeOffset("DeletedUtc").HasValue;

    public static BackupTask Read(TableEntity row) => new(row.RowKey, row.GetString("Name")!,
        row.GetString("LocalTime")!, !IsDeleted(row) && row.GetBoolean("Enabled") == true,
        JsonSerializer.Deserialize<TaskScope>(row.GetString("ScopeJson")!, JobStore.Json)!,
        row.GetDateTimeOffset("EffectiveFromUtc")!.Value, row.ETag.ToString());
}
