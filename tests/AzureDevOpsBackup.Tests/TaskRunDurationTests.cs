using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Backup;

namespace AzureDevOpsBackup.Tests;

public sealed class TaskRunDurationTests
{
    private static TableEntity Run(string task, string batch, int created, int? ended) => new()
    {
        ["TaskId"] = task,
        ["BatchId"] = batch,
        ["CreatedUtc"] = DateTimeOffset.UnixEpoch.AddSeconds(created),
        ["EndedUtc"] = ended.HasValue ? DateTimeOffset.UnixEpoch.AddSeconds(ended.Value) : null
    };

    [Fact]
    public void MeasuresWallClockIncludingQueueAndParallelJobsAndSkipsUnfinishedBatches()
    {
        var durations = TaskRunDuration.Latest([
            Run("task", "old", 0, 100),
            Run("task", "latest", 200, 230), Run("task", "latest", 205, 250),
            Run("task", "running", 300, 320), Run("task", "running", 300, null),
            Run("other", "latest", 200, 210)]);
        Assert.Equal(50_000L, durations["task"]);
        Assert.Equal(10_000L, durations["other"]);
    }

    [Fact]
    public void MissingOrLegacyJobsDoNotProduceAnEstimate()
    {
        var legacy = Run("task", "old", 0, 10);
        legacy.Remove("TaskId");
        Assert.Empty(TaskRunDuration.Latest([legacy, Run("task", "running", 0, null)]));
    }
}
