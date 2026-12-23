using Azure.Data.Tables;
using AzureDevOpsBackup.Services.Storage;

namespace AzureDevOpsBackup.Services.AzureDevOps;

public sealed class Discovery(BackupStorage storage, IDevOpsClient source, TimeProvider clock)
{
    public async Task SynchronizeAsync(TableEntity organization, CancellationToken ct)
    {
        var orgKey = organization.RowKey;
        var org = DevOpsClient.ParseOrganization(organization.GetString("BaseUrl")!);
        try
        {
            var projects = await source.ProjectsAsync(org, ct);
            // 只有完整取得所有清單後，才更新缺少的來源。
            var inventory = new Dictionary<Guid, IReadOnlyList<SourceRepository>>();
            foreach (var project in projects)
                inventory.Add(project.Id, await source.RepositoriesAsync(org, project.Id, ct));

            var now = clock.GetUtcNow();
            var seenProjects = new HashSet<string>(StringComparer.Ordinal);
            foreach (var project in projects)
            {
                var projectKey = BackupStorage.Key(orgKey, project.Id.ToString("N"));
                seenProjects.Add(projectKey);
                var row = BackupStorage.Row(orgKey, projectKey, now);
                var existing = await storage.ReadAsync("Projects", orgKey, projectKey, ct);
                row["Name"] = project.Name;
                row["SourceProjectId"] = project.Id.ToString("N");
                row["SourceState"] = project.State is null or "wellFormed" ? "Active" : "Disabled";
                row["LastSeenUtc"] = now;
                if (existing is null)
                {
                    row["Enabled"] = true;
                    row["SelectionMode"] = "All";
                    await storage["Projects"].AddEntityAsync(row, ct);
                }
                else
                    await storage["Projects"].UpdateEntityAsync(row, existing.ETag, TableUpdateMode.Merge, ct);

                var seenRepos = new HashSet<string>(StringComparer.Ordinal);
                foreach (var repo in inventory[project.Id])
                {
                    var repoKey = BackupStorage.Key(orgKey, projectKey, repo.Id.ToString("N"));
                    seenRepos.Add(repoKey);
                    var repoRow = BackupStorage.Row(projectKey, repoKey, now);
                    var old = await storage.ReadAsync("Repositories", projectKey, repoKey, ct);
                    repoRow["OrgKey"] = orgKey;
                    repoRow["SourceRepoId"] = repo.Id.ToString("N");
                    repoRow["Name"] = repo.Name;
                    repoRow["DefaultRef"] = repo.DefaultBranch ?? "";
                    repoRow["SourceEmpty"] = repo.HasGitRefs == false;
                    repoRow["SourceState"] = old?.GetString("SourceState") == "Deleted"
                        ? "Deleted" : repo.IsDisabled ? "Disabled" : "Active";
                    repoRow["LastSeenUtc"] = now;
                    if (old is null)
                    {
                        repoRow["FirstSeenUtc"] = now;
                        repoRow["Listed"] = false;
                        await storage["Repositories"].AddEntityAsync(repoRow, ct);
                    }
                    else
                        await storage["Repositories"].UpdateEntityAsync(repoRow, old.ETag, TableUpdateMode.Merge, ct);
                }
                await MarkMissingAsync(projectKey, seenRepos, now, ct);
            }

            await foreach (var prior in storage.Query("Projects", $"PartitionKey eq {orgKey}", ct))
            {
                if (seenProjects.Contains(prior.RowKey))
                    continue;
                prior["SourceState"] = "Missing";
                prior["UpdatedUtc"] = now;
                await storage["Projects"].UpdateEntityAsync(prior, prior.ETag, TableUpdateMode.Replace, ct);
                await MarkMissingAsync(prior.RowKey, [], now, ct);
            }

            organization["SyncState"] = "Succeeded";
            organization["LastSyncUtc"] = now;
            organization["ErrorCode"] = "";
        }
        catch (Exception exception) when (exception is HttpRequestException or InvalidDataException or Azure.Identity.AuthenticationFailedException)
        {
            organization["SyncState"] = "Failed";
            organization["ErrorCode"] = exception is HttpRequestException { StatusCode: { } status }
                ? $"DevOpsHttp{(int)status}" : "DevOpsSyncFailed";
        }
        organization["LastSyncAttemptUtc"] = organization["UpdatedUtc"] = clock.GetUtcNow();
        await storage["Organizations"].UpdateEntityAsync(organization, organization.ETag, TableUpdateMode.Replace, ct);
    }

    private async Task MarkMissingAsync(string project, HashSet<string> seen, DateTimeOffset now, CancellationToken ct)
    {
        await foreach (var prior in storage.Query("Repositories", $"PartitionKey eq {project}", ct))
        {
            if (seen.Contains(prior.RowKey) || prior.GetString("SourceState") is "Deleted" or "Missing")
                continue;
            prior["SourceState"] = "Missing";
            prior["UpdatedUtc"] = now;
            await storage["Repositories"].UpdateEntityAsync(prior, prior.ETag, TableUpdateMode.Replace, ct);
        }
    }
}


