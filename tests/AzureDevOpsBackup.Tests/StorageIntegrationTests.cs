using AzureDevOpsBackup.Services.AzureDevOps;
using AzureDevOpsBackup.Services.Notification;
using AzureDevOpsBackup.Options;
using System.Text.Json;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Git;
using AzureDevOpsBackup.Services.Storage;
using AzureDevOpsBackup.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace AzureDevOpsBackup.Tests;

public sealed class StorageIntegrationTests
{
    [AzuriteFact]
    public async Task ConfirmedDeletedRepositoriesAreHiddenFromCatalogUnprotectedAndTargets()
    {
        const string development = "UseDevelopmentStorage=true";
        var tables = new TableServiceClient(development);
        var storage = new BackupStorage(tables, new BlobContainerClient(development, "backups"),
            new BlobContainerClient(development, "control"), new QueueClient(development, "jobs"));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        foreach (var name in new[] { "Organizations", "Projects", "Repositories", "BackupJobs" })
            await tables.CreateTableIfNotExistsAsync(name, ct);
        var clock = TimeProvider.System;
        var org = BackupStorage.Row("ORG", Guid.NewGuid().ToString("N"), clock.GetUtcNow());
        org["Name"] = "Deletion test";
        org["Enabled"] = true;
        await storage["Organizations"].AddEntityAsync(org, ct);
        var project = BackupStorage.Row(org.RowKey, Guid.NewGuid().ToString("N"), clock.GetUtcNow());
        project["SourceProjectId"] = project.RowKey;
        project["Name"] = "Project";
        project["Enabled"] = true;
        project["SourceState"] = "Active";
        project["SelectionMode"] = "All";
        await storage["Projects"].AddEntityAsync(project, ct);
        var keys = new Dictionary<string, string>();
        foreach (var state in new[] { "Active", "Missing", "Disabled", "Deleted" })
        {
            var repo = BackupStorage.Row(project.RowKey, Guid.NewGuid().ToString("N"), clock.GetUtcNow());
            keys[state] = repo.RowKey;
            repo["Name"] = state;
            repo["SourceRepoId"] = repo.RowKey;
            repo["SourceState"] = state;
            await storage["Repositories"].AddEntityAsync(repo, ct);
        }
        var controller = new SourcesController(storage, clock, null!, null!, null!, null!);
        var tree = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(await controller.RepositoryTree(ct)).Value, JobStore.Json);
        var organization = Assert.Single(tree.GetProperty("organizations").EnumerateArray(),
            item => item.GetProperty("organization").GetProperty("rowKey").GetString() == org.RowKey);
        var repos = organization.GetProperty("projects")[0].GetProperty("repositories");
        Assert.Equal(3, repos.GetArrayLength());
        Assert.DoesNotContain(repos.EnumerateArray(), item => item.GetProperty("rowKey").GetString() == keys["Deleted"]);
        var unprotected = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(
            await controller.UnprotectedRepositories(null, ct, orgKey: org.RowKey)).Value, JobStore.Json);
        Assert.Equal(3, unprotected.GetProperty("items").GetArrayLength());
        Assert.DoesNotContain(unprotected.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("repoKey").GetString() == keys["Deleted"]);
        var targets = (await new JobStore(storage, clock).TargetsAsync(ct)).Where(target => target.OrgKey == org.RowKey).ToArray();
        Assert.Equal(3, targets.Length);
        Assert.DoesNotContain(targets, target => target.RepoKey == keys["Deleted"]);
        Assert.NotNull(await storage.ReadAsync("Repositories", project.RowKey, keys["Deleted"], ct));
    }

    [AzuriteFact]
    public async Task BackupTaskSchedulesSelectedRepositoriesOnceAndStopsAfterDeletion()
    {
        const string development = "UseDevelopmentStorage=true";
        var suffix = Guid.NewGuid().ToString("N");
        var tables = new TableServiceClient(development);
        var control = new BlobContainerClient(development, "task-control-" + suffix);
        var storage = new BackupStorage(tables, new BlobContainerClient(development, "task-backups-" + suffix),
            control, new QueueClient(development, "task-jobs-" + suffix));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        foreach (var name in new[] { "Organizations", "Projects", "Repositories", "BackupSchedules",
                     "BackupJobs", "SystemSettings", "AuditLogs" })
            await tables.CreateTableIfNotExistsAsync(name, ct);
        await control.CreateAsync(cancellationToken: ct);

        var due = DateTimeOffset.Parse("2026-12-17T16:10:00Z");
        var clock = new FixedClock(due.AddMinutes(-1));
        var org = BackupStorage.Row("ORG", suffix, clock.GetUtcNow());
        org["Name"] = "Task Test";
        org["Enabled"] = true;
        org["SyncState"] = "Succeeded";
        org["LastSyncAttemptUtc"] = due;
        await storage["Organizations"].AddEntityAsync(org, ct);
        var project = BackupStorage.Row(suffix, Guid.NewGuid().ToString("N"), clock.GetUtcNow());
        project["Name"] = "Project";
        project["SourceProjectId"] = project.RowKey;
        project["Enabled"] = true;
        project["SourceState"] = "Active";
        project["SelectionMode"] = "All";
        await storage["Projects"].AddEntityAsync(project, ct);
        var selected = Guid.NewGuid().ToString("N");
        var unselected = Guid.NewGuid().ToString("N");
        foreach (var key in new[] { selected, unselected })
        {
            var repo = BackupStorage.Row(project.RowKey, key, clock.GetUtcNow());
            repo["Name"] = key;
            repo["SourceRepoId"] = key;
            repo["SourceState"] = "Active";
            repo["FirstSeenUtc"] = clock.GetUtcNow();
            await storage["Repositories"].AddEntityAsync(repo, ct);
        }
        var leases = new LeaseManager(storage, clock);
        var jobs = new JobStore(storage, clock);
        var scheduler = new Scheduling(storage, jobs, null!, leases, new SystemConfiguration(storage), clock);
        await scheduler.TickAsync(ct);
        Assert.Null(await storage.ReadAsync(JobStore.Jobs, selected, "SLOT_20261217", ct));
        Assert.Null(await storage.ReadAsync(JobStore.Jobs, selected, "ACTIVE", ct));
        var controller = new BackupTasksController(storage, clock, leases)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var id = Guid.NewGuid().ToString("N");
        var input = new BackupTasksController.TaskInput("Nightly", "00:10", true, new([], [], [selected]), null);
        Assert.IsType<OkResult>(await controller.Save(id, input, ct));
        Assert.IsType<OkResult>(await controller.Save(id, input, ct));
        clock.Advance(TimeSpan.FromMinutes(2));
        await scheduler.TickAsync(ct);
        await scheduler.TickAsync(ct);

        var runs = new List<TableEntity>();
        await foreach (var run in storage.Query(JobStore.Jobs, $"PartitionKey eq {selected} and RowKey ge {"JOB_"} and RowKey lt {"JOB`"}", ct))
            runs.Add(run);
        Assert.Equal("Nightly", Assert.Single(runs).GetString("TaskName"));
        Assert.Null(await storage.ReadAsync(JobStore.Jobs, unselected, "ACTIVE", ct));
        Assert.True(await jobs.CancelAsync(runs[0], ct));
        var jobController = new JobsController(storage, clock, jobs, leases)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var runInput = new JobsController.RunTaskInput(Guid.NewGuid().ToString("N"));
        var manual = Assert.IsType<AcceptedResult>(await jobController.RunTask(id, runInput, ct));
        var receipt = JsonSerializer.SerializeToElement(manual.Value, JobStore.Json);
        var job = Assert.Single(receipt.GetProperty("accepted").EnumerateArray());
        Assert.Equal(selected, job.GetProperty("repoKey").GetString());
        var manualRow = Assert.IsType<TableEntity>(await jobs.ReadAsync(selected, job.GetProperty("jobId").GetString()!, ct));
        Assert.Equal("Manual", manualRow.GetString("Trigger"));
        Assert.Equal("Nightly", manualRow.GetString("TaskName"));
        var batchId = receipt.GetProperty("batchId").GetString();
        var batch = Assert.IsType<JsonResult>(await jobController.List(null, null, ct, batchId: batchId));
        var batchRows = JsonSerializer.SerializeToElement(batch.Value, JobStore.Json).GetProperty("items");
        Assert.Equal(manualRow.RowKey, Assert.Single(batchRows.EnumerateArray()).GetProperty("rowKey").GetString());
        var repeated = Assert.IsType<ContentResult>(await jobController.RunTask(id, runInput, ct));
        Assert.Equal(receipt.GetRawText(), repeated.Content);
        var task = Assert.Single(await scheduler.ReadTasksAsync(ct), task => task.Id == id);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Delete(id, new("stale"), ct)).StatusCode);
        Assert.IsType<OkResult>(await controller.Delete(id, new(task.ETag), ct));
        Assert.IsType<OkResult>(await controller.Delete(id, new(task.ETag), ct));
        Assert.Equal(404, Assert.IsAssignableFrom<ObjectResult>(await controller.Save(id, input, ct)).StatusCode);
        var list = Assert.IsType<JsonResult>(await controller.List(null, ct));
        var items = JsonSerializer.SerializeToElement(list.Value, JobStore.Json).GetProperty("items");
        Assert.DoesNotContain(items.EnumerateArray(), item => item.GetProperty("id").GetString() == id);

        clock.Advance(TimeSpan.FromDays(1));
        await scheduler.TickAsync(ct);
        Assert.Null(await storage.ReadAsync(JobStore.Jobs, selected, "SLOT_20261219_TASK_" + id, ct));
        Assert.NotNull(await storage.ReadAsync(JobStore.Jobs, selected, runs[0].RowKey, ct));
    }

    [AzuriteFact]
    public async Task OrganizationCanBeDisabledReenabledAndRemovedWithoutDeletingBackups()
    {
        const string development = "UseDevelopmentStorage=true";
        var suffix = Guid.NewGuid().ToString("N");
        var table = new TableServiceClient(development);
        var blob = new BlobContainerClient(development, "org-backups-" + suffix);
        var control = new BlobContainerClient(development, "org-control-" + suffix);
        var storage = new BackupStorage(table, blob, control, new QueueClient(development, "org-jobs-" + suffix));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        foreach (var name in new[] { "Organizations", "Projects", "Repositories", "AuditLogs" })
            await table.CreateTableIfNotExistsAsync(name, ct);
        await blob.CreateAsync(cancellationToken: ct);
        await control.CreateAsync(cancellationToken: ct);

        var clock = TimeProvider.System;
        var controller = new SourcesController(storage, clock, null!, null!, null!, new LeaseManager(storage, clock))
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
        var nameOfOrg = "test-" + suffix;
        var key = BackupStorage.Key(nameOfOrg);
        var url = "https://dev.azure.com/" + nameOfOrg;
        Assert.IsType<JsonResult>(await controller.SaveOrganization(null, new(url, true, null), ct));
        var original = (await storage.ReadAsync("Organizations", "ORG", key, ct))!;
        var savedBackup = blob.GetBlobClient(nameOfOrg + "/Project/Repository/snapshot.bundle");
        await savedBackup.UploadAsync(BinaryData.FromString("backup"), cancellationToken: ct);

        Assert.IsType<JsonResult>(await controller.SaveOrganization(key, new(url, false, original.ETag.ToString()), ct));
        var disabled = (await storage.ReadAsync("Organizations", "ORG", key, ct))!;
        Assert.False(disabled.GetBoolean("Enabled"));
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Synchronize(key, ct)).StatusCode);
        Assert.IsType<JsonResult>(await controller.SaveOrganization(key, new(url, true, disabled.ETag.ToString()), ct));
        var enabled = (await storage.ReadAsync("Organizations", "ORG", key, ct))!;
        Assert.True(enabled.GetBoolean("Enabled"));
        Assert.Equal(400, Assert.IsAssignableFrom<ObjectResult>(
            await controller.DeleteOrganization(key, new(false, enabled.ETag.ToString()), ct)).StatusCode);
        Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(
            await controller.DeleteOrganization(key, new(true, original.ETag.ToString()), ct)).StatusCode);
        Assert.IsType<JsonResult>(await controller.DeleteOrganization(key, new(true, enabled.ETag.ToString()), ct));
        Assert.Null(await storage.ReadAsync("Organizations", "ORG", key, ct));
        Assert.True((await savedBackup.ExistsAsync(ct)).Value);
    }

    [AzuriteFact]
    public async Task ActiveRequestIsAtomicAndCompletedOutboxProjectsTheFilesWithoutRunningGitAgain()
    {
        const string development = "UseDevelopmentStorage=true";
        var blobOptions = new BlobClientOptions { };
        var tableOptions = new TableClientOptions();
        var queueOptions = new QueueClientOptions();
        blobOptions.Retry.MaxRetries = tableOptions.Retry.MaxRetries = queueOptions.Retry.MaxRetries = 0;
        var table = new TableServiceClient(development, tableOptions);
        var suffix = Guid.NewGuid().ToString("N");
        var blob = new BlobContainerClient(development, "backups-" + suffix, blobOptions);
        var control = new BlobContainerClient(development, "control-" + suffix, blobOptions);
        var queue = new QueueClient(development, "jobs-" + suffix, queueOptions);
        var storage = new BackupStorage(table, blob, control, queue);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        foreach (var name in new[] { "BackupJobs", "BackupHistories", "Repositories", "AuditLogs" })
            await table.CreateTableIfNotExistsAsync(name, ct);
        await blob.CreateAsync(cancellationToken: ct);
        await control.CreateAsync(cancellationToken: ct);
        await queue.CreateAsync(cancellationToken: ct);

        var target = new BackupTarget(suffix, "organization", "project", "demo", Guid.NewGuid(), Guid.NewGuid(),
            "Project", "Repository", "refs/heads/main", true);
        var clock = TimeProvider.System;
        var jobs = new JobStore(storage, clock);
        var leases = new LeaseManager(storage, clock);
        var batch = Guid.NewGuid().ToString("N");
        var request = "REQ_" + Guid.NewGuid().ToString("N");

        var first = await jobs.EnqueueAsync(target, batch, "Manual", request, "fixture", ct);
        Assert.NotNull(first.Job);
        Assert.Equal(first, await jobs.EnqueueAsync(target, batch, "Manual", request, "fixture", ct));
        var blocked = await jobs.EnqueueAsync(target, batch, "Manual", "REQ_other", "fixture", ct);
        Assert.True(blocked.Conflict);
        Assert.Null(blocked.Job);

        var (id, _) = first;
        var pending = await jobs.ReadAsync(suffix, id, ct);
        Assert.NotNull(pending);
        var message = System.Text.Json.JsonSerializer.Serialize(
            new QueueJob(1, suffix, id, batch, "Manual", clock.GetUtcNow()), JobStore.Json);
        await queue.SendMessageAsync(message, cancellationToken: ct);
        await queue.SendMessageAsync(message, cancellationToken: ct);
        Assert.Equal(2, (await queue.ReceiveMessagesAsync(2, TimeSpan.FromSeconds(60), ct)).Value.Length);
        await using var lease = await leases.TryAcquireAsync("execute/" + suffix, ct);
        Assert.NotNull(lease);
        Assert.Null(await leases.TryAcquireAsync("execute/" + suffix, ct));
        var claim = await jobs.ClaimAsync(pending, "fixture-owner", ct);
        Assert.NotNull(claim);
        Assert.Equal(1, claim.GetInt64("Epoch"));
        Assert.Null(await jobs.ClaimAsync(claim, "duplicate", ct));

        var paths = JobStore.PathSnapshot(claim);
        var temporary = Path.Combine(Path.GetTempPath(), suffix);
        Directory.CreateDirectory(temporary);
        try
        {
            var fixtureBundle = Path.Combine(temporary, "fixture.bundle");
            var fixtureZip = Path.Combine(temporary, "fixture.zip");
            await File.WriteAllBytesAsync(fixtureBundle, [1, 2, 3], ct);
            await File.WriteAllBytesAsync(fixtureZip, [4, 5], ct);
            var backend = new BackupBlobs(storage);
            var transfer = new PairTransfer(backend);
            var receipt = await transfer.UploadAsync(paths, new ArtifactPair(fixtureBundle, fixtureZip, 2), suffix, id, ct);
            await backend.MarkPublishedAsync(paths.Bundle, suffix, id, "bundle", ct);
            await backend.MarkPublishedAsync(paths.Zip, suffix, id, "zip", ct);
            await jobs.LogAsync(claim, "Commit", "Info", "Published backup", ct);
            await jobs.FinishAsync(claim, "Completed", null, receipt, false, ct);
            Assert.Null(await storage.ReadAsync(JobStore.Histories, "FILES_" + suffix, id, ct));
            var evt = await storage.ReadAsync(JobStore.Jobs, suffix, "OUT_" + id, ct);
            Assert.NotNull(evt);
            await jobs.ProjectAsync(evt, ct);

            var index = await storage.ReadAsync(JobStore.Histories, "FILES_" + suffix, id, ct);
            Assert.NotNull(index);
            Assert.Equal(paths.Bundle, index.GetString("BundlePath"));
            Assert.Equal(2, index.GetInt64("ZipBytes"));
            var expiry = clock.GetUtcNow().AddMinutes(15);
            var sas = await backend.DownloadAsync(paths.Zip, suffix, id, "zip", expiry, ct);
            Assert.Contains("spr=https", sas.Query);
            Assert.Contains("sp=r", sas.Query);
            Assert.Contains("sr=b", sas.Query);
            Assert.True((await blob.GetBlobClient(paths.Bundle).ExistsAsync(ct)).Value);
            Assert.Equal("Projected", (await storage.ReadAsync(JobStore.Jobs, suffix, "OUT_" + id, ct))?.GetString("State"));
            Assert.Null(await storage.ReadAsync(JobStore.Jobs, suffix, "ACTIVE", ct));

            var second = await jobs.EnqueueAsync(target, batch, "Manual", "REQ_next", "fixture", ct);
            Assert.NotNull(second.Job);
            Assert.NotEqual(id, second.Job);
            var next = await jobs.ReadAsync(suffix, second.Job, ct);
            Assert.NotNull(next);
            var controller = new JobsController(storage, clock, jobs, leases)
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            Assert.Equal(409, Assert.IsAssignableFrom<ObjectResult>(await controller.Delete(second.Job, new(suffix), ct)).StatusCode);
            var finished = Assert.IsType<JsonResult>(await controller.List("Completed", null, ct, activeOnly: true));
            Assert.Empty(JsonSerializer.SerializeToElement(finished.Value, JobStore.Json).GetProperty("items").EnumerateArray());
            Assert.IsType<OkResult>(await controller.Delete(id, new(suffix), ct));
            Assert.IsType<OkResult>(await controller.Delete(id, new(suffix), ct));
            Assert.Equal(404, Assert.IsAssignableFrom<ObjectResult>(await controller.Detail(id, suffix, ct)).StatusCode);
            var list = Assert.IsType<JsonResult>(await controller.List("Completed", null, ct));
            var rows = JsonSerializer.SerializeToElement(list.Value, JobStore.Json).GetProperty("items");
            Assert.DoesNotContain(rows.EnumerateArray(), row => row.GetProperty("rowKey").GetString() == "JOB_" + id);
            var active = Assert.IsType<JsonResult>(await controller.List(null, null, ct, activeOnly: true));
            var activeRows = JsonSerializer.SerializeToElement(active.Value, JobStore.Json).GetProperty("items");
            Assert.Contains(activeRows.EnumerateArray(), row => row.GetProperty("rowKey").GetString() == "JOB_" + second.Job);
            Assert.NotNull(await storage.ReadAsync(JobStore.Histories, "FILES_" + suffix, id, ct));
            Assert.True((await blob.GetBlobClient(paths.Bundle).ExistsAsync(ct)).Value);
            var archive = new ArchiveController(storage, clock, backend, new SystemConfiguration(storage))
            {
                ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
            };
            var ended = (await jobs.ReadAsync(suffix, id, ct))!.GetDateTimeOffset("EndedUtc");
            var filter = new ArchiveController.HistoryFilter { RepoKey = suffix };
            var before = Assert.IsType<JsonResult>(await archive.History(filter, null, ct));
            Assert.Single(JsonSerializer.SerializeToElement(before.Value, JobStore.Json).GetProperty("items").EnumerateArray());
            var detail = Assert.IsType<JsonResult>(await archive.HistoryDetail(id, ended, ct));
            var detailJson = JsonSerializer.SerializeToElement(detail.Value, JobStore.Json);
            Assert.Equal("fixture", detailJson.GetProperty("RequestedBy").GetString());
            Assert.Equal("Published backup", Assert.Single(detailJson.GetProperty("details").EnumerateArray()).GetProperty("Message").GetString());
            Assert.IsType<OkResult>(await archive.DeleteHistory(id, new(ended), ct));
            Assert.IsType<OkResult>(await archive.DeleteHistory(id, new(ended), ct));
            var after = Assert.IsType<JsonResult>(await archive.History(filter, null, ct));
            Assert.Empty(JsonSerializer.SerializeToElement(after.Value, JobStore.Json).GetProperty("items").EnumerateArray());
            using var csv = new MemoryStream();
            archive.Response.Body = csv;
            await archive.Export(filter, ct);
            Assert.DoesNotContain(id, System.Text.Encoding.UTF8.GetString(csv.ToArray()));
            Assert.NotNull(await storage.ReadAsync(JobStore.Histories, "FILES_" + suffix, id, ct));
            Assert.True(await jobs.CancelAsync(next, ct));
            Assert.Equal("Cancelled", (await jobs.ReadAsync(suffix, second.Job, ct))?.GetString("Status"));
            Assert.False((await storage.ReadAsync(JobStore.Jobs, suffix, "OUT_" + second.Job, ct))?.GetBoolean("Notify"));
        }
        finally { Directory.Delete(temporary, recursive: true); }
    }

    [AzuriteFact]
    public async Task FortyFailuresSendOneImmediateOneGroupAndAnIndependentSummary()
    {
        const string development = "UseDevelopmentStorage=true";
        const string groupOrg = "notification-fixture";
        var table = new TableServiceClient(development);
        var control = new BlobContainerClient(development, "mail-control-" + Guid.NewGuid().ToString("N"));
        var storage = new BackupStorage(table, new BlobContainerClient(development, "backups"),
            control, new QueueClient(development, "backup-jobs"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        foreach (var name in new[] { "BackupJobs", "BackupHistories", "NotificationSettings", "AuditLogs" })
            await table.CreateTableIfNotExistsAsync(name, ct);
        await control.CreateAsync(cancellationToken: ct);

        var clock = new FixedClock(DateTimeOffset.Parse("2030-06-17T00:01:00Z"));
        var mail = new RecordingMail();
        var jobs = new JobStore(storage, clock);
        var service = new Notifications(storage, jobs, mail, new LeaseManager(storage, clock),
            Microsoft.Extensions.Options.Options.Create(new AppOptions { PublicBaseUrl = "https://backup.example.test" }), clock);
        var config = BackupStorage.Row("SETTINGS", "Mail", clock.GetUtcNow());
        config["ToJson"] = "[\"to@example.test\"]";
        config["SummaryMode"] = "Daily";
        config["SummaryTime"] = "08:00";
        config["GroupMinutes"] = 15;
        await storage["NotificationSettings"].UpsertEntityAsync(config, TableUpdateMode.Replace, ct);

        for (var number = 0; number < 40; number++)
        {
            var ended = clock.GetUtcNow().AddMinutes(-5).AddSeconds(number);
            var repo = Guid.NewGuid().ToString("N");
            var id = Guid.NewGuid().ToString("N");
            var job = BackupStorage.Row(repo, "JOB_" + id, ended);
            job["SettingsJson"] = JsonSerializer.Serialize(new BackupTarget(repo, groupOrg, "p", "example", Guid.NewGuid(),
                Guid.NewGuid(), "Project", "Repo " + number, null, true), JobStore.Json);
            job["Status"] = "Failed";
            job["Phase"] = "Upload";
            job["ErrorCode"] = "FixtureUploadFailed";
            job["StartedUtc"] = ended.AddSeconds(-30);
            job["EndedUtc"] = ended;
            var evt = BackupStorage.Row(repo, "OUT_" + id, ended);
            evt["JobId"] = id;
            evt["State"] = "Pending";
            evt["Notify"] = true;
            await storage[JobStore.Jobs].SubmitTransactionAsync([
                new(TableTransactionActionType.Add, job), new(TableTransactionActionType.Add, evt)], ct);
        }

        await service.TickAsync(ct);
        Assert.Equal(2, mail.Sent.Count);
        Assert.Single(mail.Sent, item => item.Subject.Contains("Failed"));
        var summary = Assert.Single(mail.Sent, item => item.Subject.Contains("每日備份報告"));
        Assert.Contains("失敗：40 筆", summary.Body);
        Assert.Contains("資料不完整", summary.Body);
        clock.Advance(TimeSpan.FromMinutes(12));
        await service.TickAsync(ct);
        await service.TickAsync(ct);
        Assert.Equal(3, mail.Sent.Count);
        Assert.Contains("新增 39 筆", mail.Sent[^1].Subject);
    }

    [AzuriteFact]
    public async Task DiscoveryAcrossTwoOrganizationsPreservesSelectionAcrossRenameAndDoesNotInferDeletionFrom403()
    {
        const string development = "UseDevelopmentStorage=true";
        var table = new TableServiceClient(development);
        var storage = new BackupStorage(table, new BlobContainerClient(development, "backups"),
            new BlobContainerClient(development, "control"), new QueueClient(development, "backup-jobs"));
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = deadline.Token;
        foreach (var name in new[] { "Organizations", "Projects", "Repositories" })
            await table.CreateTableIfNotExistsAsync(name, ct);

        var orgNames = new[] { "first-" + Guid.NewGuid().ToString("N"), "second-" + Guid.NewGuid().ToString("N") };
        var source = new DiscoveryFixture();
        var sync = new Discovery(storage, source, TimeProvider.System);
        for (var index = 0; index < orgNames.Length; index++)
        {
            var name = orgNames[index];
            var key = BackupStorage.Key(name);
            var org = BackupStorage.Row("ORG", key, DateTimeOffset.UtcNow);
            org["BaseUrl"] = "https://dev.azure.com/" + name;
            org["Name"] = name;
            org["Enabled"] = true;
            await storage["Organizations"].AddEntityAsync(org, ct);
            var projects = Enumerable.Range(0, index == 0 ? 3 : 2).Select(number =>
                new SourceProject(Guid.NewGuid(), "Project " + number, "wellFormed")).ToArray();
            source.Projects.Add(name, projects);
            foreach (var project in projects)
                source.Repos[project.Id] = [new SourceRepository(Guid.NewGuid(), "Original", "refs/heads/main", false)];
            await sync.SynchronizeAsync((await storage.ReadAsync("Organizations", "ORG", key, ct))!, ct);
            Assert.Equal("Succeeded", (await storage.ReadAsync("Organizations", "ORG", key, ct))?.GetString("SyncState"));
        }

        var orgName = orgNames[0];
        var orgKey = BackupStorage.Key(orgName);
        var watched = source.Projects[orgName][0];
        var keyProject = BackupStorage.Key(orgKey, watched.Id.ToString("N"));
        var item = source.Repos[watched.Id][0];
        var keyRepo = BackupStorage.Key(orgKey, keyProject, item.Id.ToString("N"));
        var first = (await storage.ReadAsync("Repositories", keyProject, keyRepo, ct))!;
        Assert.NotNull(first.GetDateTimeOffset("FirstSeenUtc"));
        Assert.False(first.ContainsKey("Approved"));
        first["Listed"] = true;
        await storage["Repositories"].UpdateEntityAsync(first, first.ETag, TableUpdateMode.Replace, ct);
        source.Repos[watched.Id] = [item with { Name = "Renamed" }, new(Guid.NewGuid(), "Original", null, false)];
        await sync.SynchronizeAsync((await storage.ReadAsync("Organizations", "ORG", orgKey, ct))!, ct);
        var renamed = (await storage.ReadAsync("Repositories", keyProject, keyRepo, ct))!;
        Assert.True(renamed.GetBoolean("Listed"));
        Assert.Equal(first.GetDateTimeOffset("FirstSeenUtc"), renamed.GetDateTimeOffset("FirstSeenUtc"));
        Assert.Equal("Renamed", renamed.GetString("Name"));
        var replacement = source.Repos[watched.Id][1];
        var replacementKey = BackupStorage.Key(orgKey, keyProject, replacement.Id.ToString("N"));
        Assert.False((await storage.ReadAsync("Repositories", keyProject, replacementKey, ct))?.GetBoolean("Listed"));

        source.BlockedProject = watched.Id;
        await sync.SynchronizeAsync((await storage.ReadAsync("Organizations", "ORG", orgKey, ct))!, ct);
        Assert.Equal("Active", (await storage.ReadAsync("Repositories", keyProject, keyRepo, ct))?.GetString("SourceState"));
        Assert.Equal("DevOpsHttp403", (await storage.ReadAsync("Organizations", "ORG", orgKey, ct))?.GetString("ErrorCode"));
    }

    private sealed class DiscoveryFixture : IDevOpsClient
    {
        public Dictionary<string, SourceProject[]> Projects { get; } = [];
        public Dictionary<Guid, SourceRepository[]> Repos { get; } = [];
        public Guid? BlockedProject { get; set; }

        public Task<IReadOnlyList<SourceProject>> ProjectsAsync(string organization, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<SourceProject>>(Projects[organization]);

        public Task<IReadOnlyList<SourceRepository>> RepositoriesAsync(string organization, Guid project, CancellationToken ct) =>
            project == BlockedProject ? throw new HttpRequestException("Fixture forbidden", null, System.Net.HttpStatusCode.Forbidden)
                : Task.FromResult<IReadOnlyList<SourceRepository>>(Repos[project]);
    }

    private sealed class FixedClock(DateTimeOffset current) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan elapsed) => current += elapsed;
    }

    private sealed class RecordingMail : IMailSender
    {
        public List<(string Subject, string Body)> Sent { get; } = [];
        public Task<MailResult> SendAsync(MailRecipients recipients, string subject, string body, CancellationToken ct, string? html = null)
        {
            Sent.Add((subject, body));
            return Task.FromResult(new MailResult("Accepted", "fixture"));
        }
    }

    private sealed class AzuriteFactAttribute : FactAttribute
    {
        public AzuriteFactAttribute()
        {
            if (Environment.GetEnvironmentVariable("AZURE_BACKUP_TEST_AZURITE") != "1")
                Skip = "需要以獨立資料目錄啟動本機 Azurite，詳見部署文件。";
        }
    }
}




