using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Storage;
using System.Text.Json;

namespace AzureDevOpsBackup.BackgroundServices;

public abstract class ScopedLoop(IServiceScopeFactory factory, TimeProvider clock, ILogger logger, TimeSpan interval)
    : BackgroundService
{
    protected IServiceScopeFactory Factory { get; } = factory;
    protected TimeProvider Clock { get; } = clock;

    protected sealed override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await using var scope = Factory.CreateAsyncScope();
                await TickAsync(scope.ServiceProvider, stoppingToken);
                var heartbeat = BackupStorage.Row("HEARTBEAT", GetType().Name, Clock.GetUtcNow());
                heartbeat["State"] = "正常";
                await scope.ServiceProvider.GetRequiredService<BackupStorage>()["SystemSettings"]
                    .UpsertEntityAsync(heartbeat, TableUpdateMode.Replace, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
            catch (Exception e)
            {
                logger.LogWarning("{Service} 作業未完成，錯誤類型 {ErrorType}", GetType().Name, e.GetType().Name);
            }
            await Task.Delay(interval, Clock, stoppingToken);
        }
    }

    protected abstract Task TickAsync(IServiceProvider scope, CancellationToken ct);
}

public sealed class DispatchLoop(IServiceScopeFactory factory, TimeProvider clock, ILogger<DispatchLoop> logger)
    : ScopedLoop(factory, clock, logger, TimeSpan.FromSeconds(5))
{
    protected override async Task TickAsync(IServiceProvider scope, CancellationToken ct)
    {
        var storage = scope.GetRequiredService<BackupStorage>();
        var leases = scope.GetRequiredService<LeaseManager>();
        await using var lease = await leases.TryAcquireAsync("dispatch", ct);
        if (lease is null)
            return;
        var now = Clock.GetUtcNow();
        await foreach (var row in storage.Query(JobStore.Jobs, $"Status eq {"Pending"}", lease.Token))
        {
            if (row.GetString("DispatchState") == "Sent" && row.GetDateTimeOffset("DispatchedUtc") > now.AddMinutes(-30))
                continue;
            var message = new QueueJob(1, row.PartitionKey, JobStore.Id(row), row.GetString("BatchId")!,
                row.GetString("Trigger")!, row.GetDateTimeOffset("CreatedUtc")!.Value);
            await storage.Jobs.SendMessageAsync(JsonSerializer.Serialize(message, JobStore.Json), cancellationToken: lease.Token);
            row["DispatchState"] = "Sent";
            row["DispatchedUtc"] = row["UpdatedUtc"] = now;
            try { await storage[JobStore.Jobs].UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, lease.Token); }
            catch (RequestFailedException e) when (e.Status == 412) { }
        }
    }
}

public sealed class WorkerLoop(IServiceScopeFactory factory, TimeProvider clock, ILogger<WorkerLoop> logger)
    : ScopedLoop(factory, clock, logger, TimeSpan.FromSeconds(2))
{
    private readonly List<Task> running = [];

    protected override async Task TickAsync(IServiceProvider scope, CancellationToken ct)
    {
        running.RemoveAll(task => task.IsCompleted);
        var configured = await scope.GetRequiredService<SystemConfiguration>().GeneralAsync(ct);
        var capacity = Math.Min(32, configured.Concurrency - running.Count);
        if (capacity <= 0)
            return;
        var queue = scope.GetRequiredService<BackupStorage>().Jobs;
        var messages = (await queue.ReceiveMessagesAsync(capacity, TimeSpan.FromSeconds(60), ct)).Value;
        foreach (var message in messages)
        {
            running.Add(Task.Run(async () =>
            {
                try
                {
                    await using var workerScope = Factory.CreateAsyncScope();
                    await workerScope.ServiceProvider.GetRequiredService<BackupWorker>().ProcessAsync(message, ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                catch (Exception e)
                {
                    logger.LogWarning("佇列工作未完成，錯誤類型 {ErrorType}", e.GetType().Name);
                }
            }, CancellationToken.None));
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await Task.WhenAll(running).WaitAsync(cancellationToken);
    }
}


