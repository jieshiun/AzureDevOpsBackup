using Azure.Data.Tables;

namespace AzureDevOpsBackup.Services.Backup;

public static class TaskRunDuration
{
    public static Dictionary<string, long?> Latest(IEnumerable<TableEntity> jobs) => jobs
        .Where(row => row.GetString("TaskId") is not null && row.GetString("BatchId") is not null)
        .GroupBy(row => (Task: row.GetString("TaskId")!, Batch: row.GetString("BatchId")!))
        .Where(batch => batch.All(row => row.GetDateTimeOffset("EndedUtc").HasValue &&
            row.GetDateTimeOffset("CreatedUtc").HasValue))
        .Select(batch => new
        {
            batch.Key.Task,
            Created = batch.Min(row => row.GetDateTimeOffset("CreatedUtc")!.Value),
            Ended = batch.Max(row => row.GetDateTimeOffset("EndedUtc")!.Value)
        })
        .GroupBy(batch => batch.Task)
        .ToDictionary(group => group.Key, group =>
        {
            var latest = group.OrderByDescending(batch => batch.Created).ThenByDescending(batch => batch.Ended).First();
            return (long?)Math.Max(0, (long)(latest.Ended - latest.Created).TotalMilliseconds);
        });
}
