using Azure;
using Azure.Data.Tables;
using Azure.Storage.Queues.Models;
using AzureDevOpsBackup.Options;
using AzureDevOpsBackup.Services.AzureDevOps;
using AzureDevOpsBackup.Services.Git;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.Extensions.Options;
using System.Text.Json;

namespace AzureDevOpsBackup.Services.Backup;

public sealed class BackupWorker(BackupStorage storage, JobStore jobs, LeaseManager leases, BackupBlobs blobs,
    PairTransfer transfer, IDevOpsTokenProvider identity, SystemConfiguration settings, IOptions<GitOptions> gitOptions,
    JobWorkspace workspace, TimeProvider clock, ILogger<BackupWorker> logger)
{
    public async Task ProcessAsync(QueueMessage message, CancellationToken stopping)
    {
        QueueJob? request;
        try { request = JsonSerializer.Deserialize<QueueJob>(message.Body.ToString(), JobStore.Json); }
        catch (JsonException) { request = null; }
        if (request?.V != 1 || !Guid.TryParseExact(request.RepoKey, "N", out _) ||
            !Guid.TryParseExact(request.JobId, "N", out _) || !Guid.TryParseExact(request.BatchId, "N", out _))
        {
            await storage.AuditAsync(clock.GetUtcNow(), "QueueQuarantine", "backup-jobs", "UnsupportedMessage",
                message.MessageId, stopping, category: "System");
            await storage.Jobs.DeleteMessageAsync(message.MessageId, message.PopReceipt, stopping);
            return;
        }

        var row = await jobs.ReadAsync(request.RepoKey, request.JobId, stopping);
        if (row?.GetString("Status") != "Pending")
        {
            await storage.Jobs.DeleteMessageAsync(message.MessageId, message.PopReceipt, stopping);
            return;
        }
        var configuration = await settings.GeneralAsync(stopping);
        await using var slot = await leases.TryTakeSlotAsync(configuration.Concurrency, stopping);
        if (slot is null)
            return;
        await using var repo = await leases.TryAcquireAsync("execute/" + request.RepoKey, stopping);
        if (repo is null)
            return;
        var claim = await jobs.ClaimAsync(row, Guid.NewGuid().ToString("N"), stopping);
        if (claim is null)
            return;

        using var elapsed = new CancellationTokenSource(TimeSpan.FromMinutes(configuration.TimeoutMinutes), clock);
        using var work = CancellationTokenSource.CreateLinkedTokenSource(stopping, elapsed.Token, slot.Token, repo.Token);
        using var endHeartbeat = new CancellationTokenSource();
        var receipt = message.PopReceipt;
        var heartbeat = HeartbeatAsync();
        var repoKey = request.RepoKey;
        var id = request.JobId;
        var paths = JobStore.PathSnapshot(claim);
        var status = "Interrupted";
        string? error = null;
        string? errorDetail = null;
        PublishedPair? publication = null;
        var workspaceCreated = false;
        var startedUpload = false;
        WorkLease? commitLease = null;
        try
        {
            var current = (await jobs.TargetsAsync(work.Token)).SingleOrDefault(target => target.RepoKey == repoKey);
            if (current?.Eligible != true)
                status = "Skipped";
            else
            {
                var target = JobStore.Target(claim);
                var directory = await workspace.CreateAsync(id, work.Token);
                workspaceCreated = true;
                var git = new GitProcess(gitOptions.Value.ExecutablePath, directory);
                await PhaseAsync("Auth", work.Token);
                var token = await identity.GetTokenAsync(work.Token);
                await PhaseAsync("Clone", work.Token);
                var mirror = Path.Combine(directory, "mirror.git");
                await GitArtifacts.CloneAsync(git, target.Organization, target.SourceProjectId,
                    target.SourceRepoId, mirror, token, work.Token);
                var artifacts = await GitArtifacts.CreateAsync(git, mirror, Path.Combine(directory, "out"),
                    target.DefaultRef, PhaseAsync, work.Token, configuration.BackupZip);
                if (artifacts is null)
                {
                    status = "Skipped";
                    error = "EmptyRepository";
                }
                else
                {
                    await PhaseAsync("Upload", work.Token);
                    startedUpload = true;
                    publication = await transfer.UploadAsync(paths, artifacts, repoKey, id, work.Token);
                    await PhaseAsync("Commit", work.Token);
                    commitLease = await leases.AcquireAsync("publish/" + repoKey, work.Token)
                        ?? throw new OperationCanceledException(work.Token);
                    using var committing = CancellationTokenSource.CreateLinkedTokenSource(work.Token, commitLease.Token);
                    var latest = await storage.ReadAsync("Repositories", target.ProjectId, repoKey, committing.Token);
                    if (latest?.GetString("SourceState") == "Deleted")
                        status = "Cancelled";
                    else
                    {
                        await blobs.MarkPublishedAsync(paths.Bundle, repoKey, id, "bundle", committing.Token);
                        if (publication.ZipETag is not null)
                            await blobs.MarkPublishedAsync(paths.Zip, repoKey, id, "zip", committing.Token);
                        committing.Token.ThrowIfCancellationRequested();
                        await jobs.FinishAsync(claim, "Completed", null, publication, true, committing.Token);
                        status = "Completed";
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            status = stopping.IsCancellationRequested || slot.Token.IsCancellationRequested || repo.Token.IsCancellationRequested
                ? "Interrupted" : elapsed.IsCancellationRequested ? "Timeout" : "Interrupted";
            error = status;
        }
        catch (GitCommandException e)
        {
            status = "Failed";
            error = e.Message;
            errorDetail = e.Detail;
        }
        catch (Exception e) when (e is RequestFailedException or IOException or InvalidOperationException or
            System.ComponentModel.Win32Exception or Azure.Identity.AuthenticationFailedException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        {
            status = "Failed";
            error = e switch
            {
                RequestFailedException storageError => "StorageHttp" + storageError.Status,
                Azure.Identity.AuthenticationFailedException => "DevOpsIdentityFailed",
                System.Text.DecoderFallbackException => "GitPathEncodingUnsupported",
                IOException when e.Message is "WorkspaceMountMissing" or "WorkspaceMarkerInvalid" or
                    "WorkspacePathInvalid" or "WorkspaceLinkRejected" or "WorkspaceJobExists" or
                    "GitExecutablePathInvalid" or "GitStartFailed" or "InvalidGitRefs" or "InvalidGitBlob" => e.Message,
                _ => "BackupOperationFailed"
            };
        }
        finally
        {
            if (commitLease is not null)
                await commitLease.DisposeAsync();
            await endHeartbeat.CancelAsync();
            await heartbeat;

            if (!repo.Token.IsCancellationRequested && !slot.Token.IsCancellationRequested || stopping.IsCancellationRequested)
            {
                using var finish = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                var ct = finish.Token;
                // 若提交回應遺失，先確認終態再決定是否清除檔案。
                var latest = await jobs.ReadAsync(repoKey, id, ct);
                if (JobStore.Owns(claim, latest))
                {
                    await jobs.FinishAsync(claim, status == "Completed" ? "Failed" : status,
                        error, null, workspaceCreated || startedUpload, ct, errorDetail);
                    latest = await jobs.ReadAsync(repoKey, id, ct);
                }
                if (latest is not null && !JobStore.Owns(claim, latest))
                    await CleanAsync(latest, ct);
                await storage.Jobs.DeleteMessageAsync(message.MessageId, receipt, ct);
            }
        }

        async Task PhaseAsync(string phase, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (!await jobs.ChangeRunningAsync(claim, job => job["Phase"] = phase, ct))
                throw new OperationCanceledException();
            await jobs.LogAsync(claim, phase, "Information", "階段開始", ct);
        }

        async Task HeartbeatAsync()
        {
            try
            {
                using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5), clock);
                var ticks = 0;
                while (await timer.WaitForNextTickAsync(endHeartbeat.Token))
                {
                    if (!await jobs.ChangeRunningAsync(claim, job => job["HeartbeatUtc"] = clock.GetUtcNow(), endHeartbeat.Token))
                    {
                        await work.CancelAsync();
                        return;
                    }
                    if (++ticks % 4 == 0)
                        receipt = (await storage.Jobs.UpdateMessageAsync(message.MessageId, receipt, message.Body,
                            TimeSpan.FromSeconds(60), endHeartbeat.Token)).Value.PopReceipt;
                }
            }
            catch (OperationCanceledException) when (endHeartbeat.IsCancellationRequested) { }
            catch (RequestFailedException e)
            {
                logger.LogWarning("備份心跳失敗，HTTP {Status}", e.Status);
                await work.CancelAsync();
            }
        }
    }

    public async Task CleanAsync(TableEntity row, CancellationToken ct)
    {
        if (row.GetString("CleanupState") != "Pending" || row.GetString("Status") is "Pending" or "Running")
            return;
        var id = JobStore.Id(row);
        if (row.GetString("Status") != "Completed")
            await transfer.RollbackAsync(JobStore.PathSnapshot(row), row.PartitionKey, id, ct);
        workspace.Delete(id);
        row["CleanupState"] = "None";
        row["UpdatedUtc"] = clock.GetUtcNow();
        await storage[JobStore.Jobs].UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, ct);
    }
}




