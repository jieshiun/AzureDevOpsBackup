using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;

namespace AzureDevOpsBackup.Services.Storage;

public sealed class LeaseManager(BackupStorage storage, TimeProvider time)
{
    public async Task<WorkLease?> TryAcquireAsync(string key, CancellationToken ct)
    {
        var blob = storage.Control.GetBlobClient("locks/" + key);
        try
        {
            await blob.UploadAsync(BinaryData.FromBytes([]),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All } }, ct);
        }
        catch (RequestFailedException e) when (e.Status is 409 or 412) { }
        var lease = blob.GetBlobLeaseClient(Guid.NewGuid().ToString("D"));
        try
        {
            await lease.AcquireAsync(TimeSpan.FromSeconds(60), cancellationToken: ct);
            return new(lease, time, ct);
        }
        catch (RequestFailedException e) when (e.Status == 409) { return null; }
    }

    public async Task<WorkLease?> AcquireAsync(string key, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            if (await TryAcquireAsync(key, ct) is { } lease)
                return lease;
            await Task.Delay(TimeSpan.FromSeconds(1), time, ct);
        }
        return null;
    }

    public async Task<WorkLease?> TryTakeSlotAsync(int count, CancellationToken ct)
    {
        // 序列化名額配置，縮減時先等待編號超出新上限的工作退出。
        await using var gate = await TryAcquireAsync("slot-allocation", ct);
        if (gate is null)
            return null;
        count = (await storage.ReadAsync("SystemSettings", "SETTINGS", "General", gate.Token))?.GetInt32("Concurrency") ?? count;
        await foreach (var item in storage.Control.GetBlobsAsync(BlobTraits.None, BlobStates.None, "locks/slot/", gate.Token))
        {
            if (item.Properties.LeaseState == LeaseState.Leased &&
                int.TryParse(item.Name.AsSpan("locks/slot/".Length), out var number) && number >= count)
                return null;
        }
        for (var index = 0; index < count; index++)
        {
            if (await TryAcquireAsync($"slot/{index}", ct) is { } slot)
                return slot;
        }
        return null;
    }
}

public sealed class WorkLease : IAsyncDisposable
{
    private readonly BlobLeaseClient lease;
    private readonly CancellationTokenSource source;
    private readonly Task renewal;

    public WorkLease(BlobLeaseClient lease, TimeProvider time, CancellationToken ct)
    {
        this.lease = lease;
        source = CancellationTokenSource.CreateLinkedTokenSource(ct);
        renewal = RenewAsync(time);
    }

    public CancellationToken Token => source.Token;

    private async Task RenewAsync(TimeProvider time)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(20), time);
            while (await timer.WaitForNextTickAsync(source.Token))
                await lease.RenewAsync(cancellationToken: source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        catch (RequestFailedException)
        {
            await source.CancelAsync();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await source.CancelAsync();
        try
        {
            await renewal;
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await lease.ReleaseAsync(cancellationToken: deadline.Token);
        }
        catch (Exception e) when (e is RequestFailedException or OperationCanceledException) { }
        finally { source.Dispose(); }
    }
}



