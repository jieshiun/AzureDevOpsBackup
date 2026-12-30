using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Controllers;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Git;
using AzureDevOpsBackup.Services.Notification;
using AzureDevOpsBackup.Services.Storage;

namespace AzureDevOpsBackup.Tests;

public sealed class RulesTests
{
    private static readonly DateTimeOffset Due = DateTimeOffset.Parse("2026-12-16T18:00:00Z");

    [Theory]
    [InlineData("Deleted", true)]
    [InlineData("Missing", false)]
    [InlineData("Disabled", false)]
    [InlineData("Active", false)]
    [InlineData(null, false)]
    public void OnlyConfirmedDeletionRemovesRepositoryFromCatalog(string? state, bool expected)
    {
        var repo = new TableEntity();
        if (state is not null)
            repo["SourceState"] = state;
        Assert.Equal(expected, JobStore.IsRepositoryDeleted(repo));
    }

    [Theory]
    [InlineData("All", false, true, true)]
    [InlineData("All", true, false, true)]
    [InlineData("All", false, null, true)]
    [InlineData("Include", false, true, false)]
    [InlineData("Include", true, true, true)]
    [InlineData("Exclude", false, true, true)]
    [InlineData("Exclude", true, true, false)]
    public void EligibilityEnforcesProjectPolicyRegardlessOfLegacyApproval(string mode, bool listed, bool? approved, bool expected)
    {
        var org = new TableEntity { ["Enabled"] = true };
        var project = new TableEntity { ["Enabled"] = true, ["SourceState"] = "Active", ["SelectionMode"] = mode };
        var repo = new TableEntity { ["SourceState"] = "Active", ["Listed"] = listed };
        if (approved.HasValue)
            repo["Approved"] = approved.Value;
        Assert.Equal(expected, JobStore.Eligible(org, project, repo));
    }

    [Fact]
    public void EligibilityReportsEveryBlockingCondition()
    {
        var org = new TableEntity { ["Enabled"] = false };
        var project = new TableEntity { ["Enabled"] = false, ["SourceState"] = "Disabled", ["SelectionMode"] = "Exclude" };
        var repo = new TableEntity { ["SourceState"] = "Missing", ["Listed"] = true };

        Assert.Equal(["OrganizationDisabled", "ProjectDisabled", "ProjectSourceInactive", "RepositorySourceInactive", "Excluded"],
            JobStore.EligibilityReasons(org, project, repo));
    }

    [Fact]
    public void NearestNonInheritedRuleWinsAndOffHasNoSlot()
    {
        var rule = Scheduling.Effective([
            new("Inherit", null, Due, "Repository"), new("Off", null, Due, "Project"),
            new("Daily", "03:00", Due, "Organization")
        ]);
        Assert.Equal("Project", rule.Source);
        Assert.Null(Scheduling.Due(rule, Due.AddHours(3), Due.AddDays(-1), 12));
        Assert.Null(Scheduling.Next(Scheduling.Effective([]), Due));
    }

    [Fact]
    public void BackupTaskMatchesMixedScopesAndOnlySchedulesWhenEnabled()
    {
        var scope = new TaskScope(["o"], ["p"], ["r"]);
        var target = new BackupTarget("other-repo", "other-org", "other-project", "組織",
            Guid.NewGuid(), Guid.NewGuid(), "專案", "儲存庫", null, true);
        Assert.False(scope.Includes(target));
        Assert.True(scope.Includes(target with { OrgKey = "o" }));
        Assert.True(scope.Includes(target with { ProjectId = "p" }));
        Assert.True(scope.Includes(target with { RepoKey = "r" }));
        var task = new BackupTask("task", "每日備份", "02:00", true, scope, Due.AddDays(-1), "etag");
        Assert.Equal(Due, Scheduling.Due(task.Rule, Due.AddMinutes(1), DateTimeOffset.MinValue, 12)?.Due);
        Assert.Null(Scheduling.Due((task with { Enabled = false }).Rule, Due.AddMinutes(1), DateTimeOffset.MinValue, 12));
    }

    [Theory]
    [InlineData(3, false)]
    [InlineData(13, true)]
    public void CatchUpUsesTaipeiSlotAndTwelveHourWindow(int hours, bool missed)
    {
        var rule = new ScheduleRule("Daily", "02:00", Due.AddDays(-1), "Global");
        var slot = Scheduling.Due(rule, Due.AddHours(hours), Due.AddDays(-2), 12);
        Assert.NotNull(slot);
        Assert.Equal("SLOT_20261217", slot.Key);
        Assert.Equal(Due, slot.Due);
        Assert.Equal(missed, slot.Missed);
    }

    [Fact]
    public void ScheduleDoesNotBackfillBeforeDiscoveryOrSettingEffectiveTime()
    {
        var rule = new ScheduleRule("Daily", "02:00", Due, "Global");
        Assert.Null(Scheduling.Due(rule, Due.AddHours(3), Due.AddSeconds(1), 12));
        Assert.Null(Scheduling.Due(rule with { EffectiveFrom = Due.AddSeconds(1) }, Due.AddHours(3), Due, 12));
    }

    [Fact]
    public void JobPathsUseTaipeiDateAndJobIdForIndependentVersions()
    {
        var target = new BackupTarget("r", "o", "p", "組織", Guid.NewGuid(), Guid.NewGuid(), "分/隔", "a%b", null, true);
        var a = JobStore.Paths(target, "jobA", Due);
        var b = JobStore.Paths(target, "jobB", Due);
        Assert.Contains("/2026/12/17/", a.Bundle);
        Assert.Contains("a%25b", a.Bundle);
        Assert.NotEqual(a.Bundle, b.Bundle);
        Assert.Equal(a.Zip, Path.ChangeExtension(a.Bundle, ".zip"));
        Assert.Equal("feature%2Flogin", GitArtifacts.EncodeSegment("feature/login"));
        Assert.Equal("%43ON", GitArtifacts.EncodeSegment("CON"));
    }

    [Fact]
    public async Task BundleOnlyDoesNotUploadZip()
    {
        var blobs = new ResponseLossBlobs();
        var result = await new PairTransfer(blobs).UploadAsync(
            new("new.bundle", "new.zip"), new("bundle", null, 2), "repo", "job", default);
        Assert.Null(result.ZipETag);
        Assert.Equal(0, result.ZipBytes);
        Assert.Equal(2, result.BranchCount);
        Assert.Contains("new.bundle", blobs.Present);
        Assert.DoesNotContain("new.zip", blobs.Present);
    }
    [Fact]
    public async Task ZipResponseLossRollsBackBothCurrentPathsAndLeavesPriorPaths()
    {
        var blobs = new ResponseLossBlobs();
        var transfer = new PairTransfer(blobs);
        var paths = new JobPaths("new.bundle", "new.zip");
        await Assert.ThrowsAsync<IOException>(() => transfer.UploadAsync(paths, new("bundle", "zip", 2), "repo", "job", default));
        await transfer.RollbackAsync(paths, "repo", "job", default);
        Assert.Equal("previous.bundle", Assert.Single(blobs.Present));
        Assert.Equal(new[] { "new.bundle", "new.zip" }, blobs.RollbackPaths);
    }

    [Theory]
    [InlineData(" =SUM(1)", "\"' =SUM(1)\"")]
    [InlineData("a,\"b", "\"a,\"\"b\"")]
    public void CsvEscapesFormulaAndQuotes(string input, string expected) =>
        Assert.Equal(expected, ArchiveController.CsvField(input));

    [Fact]
    public void MailWindowUsesTaipeiAndThePreviousBoundary()
    {
        var now = DateTimeOffset.Parse("2026-12-17T00:10:00Z");
        var previous = DateTimeOffset.Parse("2026-12-16T00:00:00Z");
        var (from, until) = Notifications.SummaryWindow(now, "08:00", previous);
        Assert.Equal(previous, from);
        Assert.Equal(DateTimeOffset.Parse("2026-12-17T00:00:00Z"), until);
        Assert.Equal("無資料", Notifications.SuccessRate(0, 0));
        Assert.False(Notifications.Failure("Cancelled"));
        Assert.False(Notifications.Failure("Skipped"));
        Assert.True(Notifications.Failure("Interrupted"));
    }

    private sealed class ResponseLossBlobs : IBackupBlobs
    {
        public HashSet<string> Present { get; } = ["previous.bundle"];
        public List<string> RollbackPaths { get; } = [];
        public Task<(ETag Tag, long Bytes)> UploadAsync(string path, string file, string repo, string id, string kind, CancellationToken ct)
        {
            Present.Add(path);
            return kind == "zip" ? throw new IOException("ResponseLost") : Task.FromResult((new ETag("\"a\""), 3L));
        }
        public Task RollbackAsync(string path, string repo, string id, string kind, CancellationToken ct)
        {
            Assert.Equal("job", id);
            RollbackPaths.Add(path);
            Present.Remove(path);
            return Task.CompletedTask;
        }
    }
}

