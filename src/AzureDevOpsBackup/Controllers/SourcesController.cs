using Azure.Data.Tables;
using AzureDevOpsBackup.Services.AzureDevOps;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Mvc;

namespace AzureDevOpsBackup.Controllers;

public sealed class SourcesController(BackupStorage storage, TimeProvider clock, IDevOpsClient devOps,
    Scheduling scheduling, Maintenance maintenance, LeaseManager leases)
    : ManagementController(storage, clock)
{
    [HttpGet("/api/organizations")]
    public async Task<IActionResult> Organizations(string? cursor, CancellationToken ct, int pageSize = 10,
        string? sort = null, string? direction = null)
    {
        var rows = await ReadRowsAsync(Storage.Query("Organizations", $"PartitionKey eq {"ORG"}", ct), ct);
        var ordered = SortRows(rows, row => sort switch
        {
            "BaseUrl" or "Enabled" or "SyncState" or "LastSyncUtc" or "ErrorCode" => Column(row, sort),
            _ => row.GetString("Name")
        }, direction == "desc").ThenBy(row => row.RowKey, StringComparer.Ordinal);
        return Page(ordered.Select(Present), cursor, pageSize, rows.Count);
    }

    [HttpPost("/api/organizations"), HttpPost("/api/organizations/{id}/edit")]
    public async Task<IActionResult> SaveOrganization(string? id, [FromBody] OrganizationInput input, CancellationToken ct)
    {
        var name = DevOpsClient.ParseOrganization(input.BaseUrl);
        var key = BackupStorage.Key(name);
        if (id is not null && id != key)
            return Error(400, "OrganizationIdentityImmutable");
        await using var lease = await leases.TryAcquireAsync("sync/" + key, ct);
        if (lease is null)
            return Error(409, "OrganizationBusy");
        ct = lease.Token;
        var current = await Storage.ReadAsync("Organizations", "ORG", key, ct);
        if (id is not null && current is null)
            return Error(404, "OrganizationMissing");
        if (!ETagMatches(current, input.ETag))
            return Error(409, "ETagConflict");
        await AuditAsync("OrganizationEdit", key, ct, $"Enabled={input.Enabled}");
        var row = current ?? BackupStorage.Row("ORG", key, Now);
        row["Name"] = name;
        row["BaseUrl"] = "https://dev.azure.com/" + name;
        row["Enabled"] = input.Enabled;
        row["UpdatedUtc"] = Now;
        if (current is null)
        {
            row["SyncState"] = "Unknown";
            await Storage["Organizations"].AddEntityAsync(row, ct);
        }
        else
            await Storage["Organizations"].UpdateEntityAsync(row, row.ETag, TableUpdateMode.Replace, ct);
        return Json(Present((await Storage.ReadAsync("Organizations", "ORG", key, ct))!));
    }

    [HttpPost("/api/organizations/{id}/delete")]
    public async Task<IActionResult> DeleteOrganization(string id, [FromBody] OrganizationDeletionInput input, CancellationToken ct)
    {
        if (!Id(id))
            return Error(400, "InvalidIdentifier");
        if (!input.Confirmed)
            return Error(400, "DeletionConfirmationRequired");
        await using var lease = await leases.TryAcquireAsync("sync/" + id, ct);
        if (lease is null)
            return Error(409, "OrganizationBusy");
        ct = lease.Token;
        if (await Storage.ReadAsync("Organizations", "ORG", id, ct) is not { } org)
            return Error(404, "OrganizationMissing");
        if (!ETagMatches(org, input.ETag))
            return Error(409, "ETagConflict");
        await AuditAsync("OrganizationDelete", id, ct);
        await Storage["Organizations"].DeleteEntityAsync("ORG", id, org.ETag, ct);
        return Json(new { result = "已刪除組織。" });
    }

    [HttpPost("/api/organizations/{id}/test")]
    public async Task<IActionResult> TestOrganization(string id, CancellationToken ct)
    {
        if (!Id(id))
            return Error(400, "InvalidIdentifier");
        if (await Storage.ReadAsync("Organizations", "ORG", id, ct) is not { } org)
            return Error(404, "OrganizationMissing");
        await AuditAsync("OrganizationTest", id, ct);
        var name = DevOpsClient.ParseOrganization(org.GetString("BaseUrl")!);
        var projects = await devOps.ProjectsAsync(name, ct);
        foreach (var project in projects)
            await devOps.RepositoriesAsync(name, project.Id, ct);
        return Json(new { sourceState = "Readable", projectCount = projects.Count });
    }

    [HttpPost("/api/organizations/{id}/sync")]
    public async Task<IActionResult> Synchronize(string id, CancellationToken ct)
    {
        if (!Id(id))
            return Error(400, "InvalidIdentifier");
        if (await Storage.ReadAsync("Organizations", "ORG", id, ct) is not { } org)
            return Error(404, "OrganizationMissing");
        if (org.GetBoolean("Enabled") != true)
            return Error(409, "OrganizationDisabled");
        await AuditAsync("OrganizationSync", id, ct);
        await scheduling.SyncAsync(org, ct);
        var latest = await Storage.ReadAsync("Organizations", "ORG", id, ct);
        return latest is null ? Error(404, "OrganizationMissing") : Json(Present(latest));
    }

    [HttpGet("/api/repositories/tree")]
    public async Task<IActionResult> RepositoryTree(CancellationToken ct)
    {
        var (organizations, projects, repositories) = await ReadRepositoryCatalogAsync(ct);
        return Json(new
        {
            organizations = organizations.Select(org => new
            {
                organization = Present(org),
                projects = projects[org.RowKey]
                    .Where(project => project.GetString("SourceState") != "Missing")
                    .Select(project => new
                {
                    project = Present(project),
                    repositories = repositories[project.RowKey].Select(repo =>
                    {
                        var reasons = JobStore.EligibilityReasons(org, project, repo).ToArray();
                        var fields = PresentRepository(repo, reasons.Length == 0);
                        fields["ineligibilityReasons"] = reasons;
                        return fields;
                    })
                })
            }),
            asOfUtc = Now
        });
    }

    [HttpGet("/api/unprotected")]
    public async Task<IActionResult> UnprotectedRepositories(string? cursor, CancellationToken ct, int pageSize = 10,
        string? sort = null, string? direction = null, string? orgKey = null, string? projectId = null, string? repoKey = null)
    {
        if (new[] { orgKey, projectId, repoKey }.Any(id => id is not null && !Id(id)))
            return Error(400, "InvalidIdentifier");
        var (organizations, projects, repositories) = await ReadRepositoryCatalogAsync(ct);
        var candidates = (from org in organizations
                          from project in projects[org.RowKey]
                          from repo in repositories[project.RowKey]
                          where repo.GetDateTimeOffset("LastSuccessUtc") is null
                          select (Org: org, Project: project, Repo: repo)).ToArray();
        var matching = candidates.Where(item => (orgKey is null || item.Org.RowKey == orgKey) &&
            (projectId is null || item.Project.RowKey == projectId) &&
            (repoKey is null || item.Repo.RowKey == repoKey)).ToArray();
        var repoKeys = matching.Select(item => item.Repo.RowKey).ToHashSet(StringComparer.Ordinal);
        var latest = new Dictionary<string, TableEntity>(StringComparer.Ordinal);
        if (repoKeys.Count > 0)
        {
            var filter = TableClient.CreateQueryFilter($"RowKey ge {"JOB_"} and RowKey lt {"JOB`"}");
            await foreach (var job in Storage[JobStore.Jobs].QueryAsync<TableEntity>(filter,
                select: ["CreatedUtc", "Status", "ErrorCode", "DeletedUtc"], cancellationToken: ct))
            {
                if (!repoKeys.Contains(job.PartitionKey) || job.GetDateTimeOffset("DeletedUtc").HasValue)
                    continue;
                if (!latest.TryGetValue(job.PartitionKey, out var prior) ||
                    job.GetDateTimeOffset("CreatedUtc") >= prior.GetDateTimeOffset("CreatedUtc"))
                    latest[job.PartitionKey] = job;
            }
        }

        var rows = matching.Select(item =>
        {
            var job = latest.GetValueOrDefault(item.Repo.RowKey);
            return new
            {
                organization = item.Org.GetString("Name"),
                project = item.Project.GetString("Name"),
                repository = item.Repo.GetString("Name"),
                reason = UnprotectedReason(item.Org, item.Project, item.Repo, job),
                repoKey = item.Repo.RowKey
            };
        }).ToArray();
        var ordered = SortRows(rows, row => sort switch
        {
            "project" => row.project, "repository" => row.repository,
            "reason" => row.reason,
            _ => row.organization
        }, direction == "desc")
          .ThenBy(row => row.organization, StringComparer.OrdinalIgnoreCase)
          .ThenBy(row => row.project, StringComparer.OrdinalIgnoreCase)
          .ThenBy(row => row.repository, StringComparer.OrdinalIgnoreCase)
          .ThenBy(row => row.repoKey, StringComparer.Ordinal);
        return Page(ordered, cursor, pageSize, rows.Length);
    }

    private static bool IsSourceEmpty(TableEntity repo) =>
        repo.GetString("SourceState") == "Active" && repo.GetBoolean("SourceEmpty") == true;

    private static string UnprotectedReason(TableEntity org, TableEntity project, TableEntity repo, TableEntity? job)
    {
        static string SourceState(string? state) => state switch
        {
            "Active" => "作用中", "Disabled" => "停用", "Missing" => "來源已找不到", "Deleted" => "已刪除",
            "Inaccessible" => "無法存取", null or "" => "未知", _ => state
        };
        static string JobStatus(string status) => status switch
        {
            "Pending" => "等待中", "Running" => "執行中", "Completed" => "成功", "Failed" => "失敗",
            "Timeout" => "逾時", "Interrupted" => "中斷", "Cancelled" => "已取消", "Skipped" => "略過", _ => status
        };
        var reasons = JobStore.EligibilityReasons(org, project, repo).Select(code => code switch
        {
            "OrganizationDisabled" => "組織未啟用", "ProjectDisabled" => "專案未啟用",
            "ProjectSourceInactive" => "專案來源狀態：" + SourceState(project.GetString("SourceState")),
            "RepositorySourceInactive" => "儲存庫來源狀態：" + SourceState(repo.GetString("SourceState")),
            "NotIncluded" => "儲存庫未列入專案的納入名單", "Excluded" => "儲存庫列在專案的排除名單",
            "SelectionUnknown" => "無法確認專案選取政策或名單設定", _ => code
        }).ToList();
        const string empty = "儲存庫沒有可備份的內容";
        var sourceEmpty = IsSourceEmpty(repo);
        if (sourceEmpty) reasons.Add(empty + "（來源同步確認）");
        if (job?.GetString("Status") is { Length: > 0 } state)
        {
            var error = job.GetString("ErrorCode");
            var detail = error == "EmptyRepository" ? (sourceEmpty ? null : empty) : error;
            reasons.Add("最近一次備份工作：" + JobStatus(state) +
                (string.IsNullOrEmpty(detail) || detail == state ? "" : $"（{detail}）"));
        }
        return reasons.Count == 0 ? "目前沒有備份工作紀錄" : string.Join("；", reasons);
    }

    private async Task<(List<TableEntity> Organizations, ILookup<string, TableEntity> Projects,
        ILookup<string, TableEntity> Repositories)> ReadRepositoryCatalogAsync(CancellationToken ct)
    {
        var organizations = await ReadRowsAsync(Storage.Query("Organizations", $"PartitionKey eq {"ORG"}", ct), ct);
        var projects = (await ReadRowsAsync(Storage["Projects"].QueryAsync<TableEntity>(cancellationToken: ct), ct))
            .ToLookup(project => project.PartitionKey, StringComparer.Ordinal);
        var repositories = (await ReadRowsAsync(Storage["Repositories"].QueryAsync<TableEntity>(cancellationToken: ct), ct))
            .Where(repository => !JobStore.IsRepositoryDeleted(repository))
            .ToLookup(repository => repository.PartitionKey, StringComparer.Ordinal);
        return (organizations, projects, repositories);
    }

    private static Dictionary<string, object?> PresentRepository(TableEntity repo, bool eligible)
    {
        var fields = (Dictionary<string, object?>)Present(repo);
        fields["eligible"] = eligible;
        return fields;
    }

    [HttpPost("/api/repositories/{id}/confirm-deletion")]
    public async Task<IActionResult> DeleteConfirmed(string id, [FromBody] DeletionInput input, CancellationToken ct)
    {
        if (!Id(id) || !Id(input.ProjectId) || !input.Confirmed || string.IsNullOrWhiteSpace(input.Reason) || input.Reason.Length > 250)
            return Error(400, "DeletionConfirmationRequired");
        var row = await Storage.ReadAsync("Repositories", input.ProjectId, id, ct);
        if (row is null)
            return Error(404, "RepositoryMissing");
        if (!ETagMatches(row, input.ETag) || row.GetString("SourceState") != "Missing")
            return Error(409, "DeletionConfirmationConflict");
        await AuditAsync("ConfirmDeletion", id, ct, "管理員確認來源刪除");
        await maintenance.ConfirmDeletionAsync(row, ct);
        return Json(new { sourceState = "Deleted" });
    }

    public sealed record OrganizationInput(string BaseUrl, bool Enabled, string? ETag);
    public sealed record OrganizationDeletionInput(bool Confirmed, string? ETag);
    public sealed record DeletionInput(string ProjectId, string Reason, string? ETag, bool Confirmed);
}


