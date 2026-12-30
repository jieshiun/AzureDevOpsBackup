using Azure.Storage.Blobs.Specialized;
using Azure;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Sas;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Git;

namespace AzureDevOpsBackup.Services.Storage;

public interface IBackupBlobs
{
    Task<(ETag Tag, long Bytes)> UploadAsync(string path, string file, string repo, string id, string kind, CancellationToken ct);
    Task RollbackAsync(string path, string repo, string id, string kind, CancellationToken ct);
}

public sealed class BackupBlobs(BackupStorage storage) : IBackupBlobs
{
    public async Task<(ETag Tag, long Bytes)> UploadAsync(string path, string file, string repo, string id, string kind, CancellationToken ct)
    {
        await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, true);
        var response = await storage.Backups.GetBlobClient(path).UploadAsync(stream, new BlobUploadOptions
        {
            Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All },
            Metadata = new Dictionary<string, string> { ["R"] = repo, ["J"] = id, ["Kind"] = kind },
            Tags = new Dictionary<string, string> { ["Retention"] = "Staging" }
        }, ct);
        return (response.Value.ETag, stream.Length);
    }

    public async Task RollbackAsync(string path, string repo, string id, string kind, CancellationToken ct)
    {
        var client = storage.Backups.GetBlobClient(path);
        try
        {
            var properties = (await client.GetPropertiesAsync(cancellationToken: ct)).Value;
            if (!Owned(properties.Metadata, repo, id, kind))
                throw new InvalidOperationException("RollbackOwnershipMismatch");
            await client.DeleteAsync(DeleteSnapshotsOption.IncludeSnapshots,
                new BlobRequestConditions { IfMatch = properties.ETag }, ct);
        }
        catch (RequestFailedException e) when (Missing(e)) { }
    }

    public async Task MarkPublishedAsync(string path, string repo, string id, string kind, CancellationToken ct)
    {
        var client = storage.Backups.GetBlobClient(path);
        var properties = (await client.GetPropertiesAsync(cancellationToken: ct)).Value;
        if (!Owned(properties.Metadata, repo, id, kind))
            throw new InvalidOperationException("BlobOwnershipMismatch");
        var lease = client.GetBlobLeaseClient(Guid.NewGuid().ToString("D"));
        await lease.AcquireAsync(TimeSpan.FromSeconds(15),
            new RequestConditions { IfMatch = properties.ETag }, ct);
        try
        {
            var tags = (await client.GetTagsAsync(cancellationToken: ct)).Value.Tags;
            if (tags.TryGetValue("Retention", out var current) && current != "Staging")
                return;
            tags["Retention"] = "Normal";
            await client.SetTagsAsync(tags, new BlobRequestConditions { LeaseId = lease.LeaseId }, ct);
        }
        finally
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try { await lease.ReleaseAsync(cancellationToken: deadline.Token); }
            catch (Exception e) when (e is RequestFailedException or OperationCanceledException) { }
        }
    }
    public async Task<Uri> DownloadAsync(string path, string repo, string id, string kind, DateTimeOffset expires, CancellationToken ct)
    {
        var client = storage.Backups.GetBlobClient(path);
        var properties = (await client.GetPropertiesAsync(cancellationToken: ct)).Value;
        if (!Owned(properties.Metadata, repo, id, kind))
            throw new InvalidOperationException("BlobOwnershipMismatch");
        var sas = new BlobSasBuilder(BlobSasPermissions.Read, expires)
        {
            BlobContainerName = client.BlobContainerName,
            BlobName = client.Name,
            Resource = "b",
            Protocol = SasProtocol.Https
        };
        return client.GenerateSasUri(sas);
    }

    public static bool Missing(RequestFailedException error) =>
        error.Status == 404 && error.ErrorCode == BlobErrorCode.BlobNotFound.ToString();

    private static bool Owned(IDictionary<string, string> metadata, string repo, string id, string kind)
    {
        var values = new Dictionary<string, string>(metadata, StringComparer.OrdinalIgnoreCase);
        return values.GetValueOrDefault("R") == repo && values.GetValueOrDefault("J") == id &&
            values.GetValueOrDefault("Kind") == kind;
    }
}

public sealed class PairTransfer(IBackupBlobs blobs)
{
    public async Task<PublishedPair> UploadAsync(JobPaths paths, ArtifactPair artifacts, string repo, string id, CancellationToken ct)
    {
        var bundle = await blobs.UploadAsync(paths.Bundle, artifacts.Bundle, repo, id, "bundle", ct);
        if (artifacts.Zip is null)
            return new(bundle.Tag.ToString(), null, bundle.Bytes, 0, artifacts.BranchCount);
        var zip = await blobs.UploadAsync(paths.Zip, artifacts.Zip, repo, id, "zip", ct);
        return new(bundle.Tag.ToString(), zip.Tag.ToString(), bundle.Bytes, zip.Bytes, artifacts.BranchCount);
    }

    public async Task RollbackAsync(JobPaths paths, string repo, string id, CancellationToken ct)
    {
        await Task.WhenAll(blobs.RollbackAsync(paths.Bundle, repo, id, "bundle", ct),
            blobs.RollbackAsync(paths.Zip, repo, id, "zip", ct));
    }
}


