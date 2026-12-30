using AzureDevOpsBackup.Services.Git;
using System.Diagnostics;
using System.IO.Compression;
using System.Text.Json;

namespace AzureDevOpsBackup.Tests;

public sealed class GitArtifactIntegrationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "backup-tests-" + Guid.NewGuid().ToString("N"));
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Theory]
    [InlineData(@"\\server\workspace\jobs\test\mirror.git")]
    [InlineData(@"\\?\UNC\server\workspace\jobs\test\mirror.git")]
    public void WindowsUncMirrorUsesAnExactGitSafeDirectory(string mirror)
    {
        if (OperatingSystem.IsWindows())
            Assert.Equal("safe.directory=%(prefix)///server/workspace/jobs/test/mirror.git",
                GitArtifacts.MirrorSafeDirectory(mirror));
    }

    [Fact]
    public async Task FailedGitCommandRetainsStderrAndRedactsTheToken()
    {
        Directory.CreateDirectory(root);
        const string token = "test-secret-token";
        var git = new GitProcess(GitExecutable(), root);

        var error = await Assert.ThrowsAsync<GitCommandException>(() =>
            git.BytesAsync(["-C", "missing-" + token, "status"], Ct, token));

        Assert.Equal("GitCommandFailed", error.Message);
        Assert.StartsWith("Git 結束代碼 128\n", error.Detail);
        Assert.Contains("cannot change to 'missing-[已遮蔽]'", error.Detail);
        Assert.DoesNotContain(token, error.Detail);
    }

    [Fact]
    public async Task MultiBranchZipAndBothUnchangedBundlesRestoreTheSameRefs()
    {
        Directory.CreateDirectory(root);
        var repo = Path.Combine(root, "source");
        Run("init", "--ref-format=reftable", "-b", "main", repo);
        File.WriteAllBytes(Path.Combine(repo, "binary.dat"), [0, 255, 13, 10, 128]);
        File.WriteAllText(Path.Combine(repo, ".gitattributes"), "binary.dat export-ignore\n");
        Run("-C", repo, "add", ".");
        Run("-C", repo, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "-m", "fixture");
        Run("-C", repo, "branch", "feature/login");
        Run("-C", repo, "branch", "Feature/Login");
        Run("-C", repo, "tag", "v1");
        var mirror = Path.Combine(repo, ".git");

        var phases = new List<string>();
        var bundleOnly = await GitArtifacts.CreateAsync(new GitProcess(GitExecutable(), root), mirror,
            Path.Combine(root, "bundle-only"), "refs/heads/main",
            (phase, _) => { phases.Add(phase); return Task.CompletedTask; }, Ct, backupZip: false);
        Assert.NotNull(bundleOnly);
        Assert.Null(bundleOnly.Zip);
        Assert.Equal(3, bundleOnly.BranchCount);
        Assert.DoesNotContain("Zip", phases);
        Assert.False(File.Exists(Path.Combine(root, "bundle-only", "repository.zip")));
        var bundleRestore = Path.Combine(root, "bundle-restore");
        Run("clone", "--mirror", "--ref-format=reftable", bundleOnly.Bundle, bundleRestore);
        Assert.Equal(Run("-C", mirror, "show-ref"), Run("-C", bundleRestore, "show-ref"));

        var originalRefs = Run("-C", mirror, "show-ref");
        var git = new GitProcess(GitExecutable(), root);
        for (var attempt = 1; attempt <= 2; attempt++)
        {
            var artifacts = await GitArtifacts.CreateAsync(git, mirror, Path.Combine(root, "out" + attempt),
                "refs/heads/main", (_, _) => Task.CompletedTask, Ct);
            Assert.NotNull(artifacts);
            Assert.Equal(3, artifacts.BranchCount);
            var restored = Path.Combine(root, "restore" + attempt);
            Run("clone", "--mirror", "--ref-format=reftable", artifacts.Bundle, restored);
            Assert.Equal(originalRefs, Run("-C", restored, "show-ref"));

            Assert.NotNull(artifacts.Zip);
            using var archive = ZipFile.OpenRead(artifacts.Zip);
            Assert.Equal(3, archive.Entries.Count(item => item.Name == "binary.dat"));
            foreach (var path in archive.Entries.Where(item => item.Name == "binary.dat").Select(item => item.FullName))
            {
                await using var file = archive.GetEntry(path)!.Open();
                using var contents = new MemoryStream();
                await file.CopyToAsync(contents, Ct);
                Assert.Equal(new byte[] { 0, 255, 13, 10, 128 }, contents.ToArray());
            }
            await using var manifestStream = archive.GetEntry("_manifest.json")!.Open();
            using var manifest = await JsonDocument.ParseAsync(manifestStream, cancellationToken: Ct);
            Assert.Equal("refs/heads/main", manifest.RootElement.GetProperty("defaultRef").GetString());
            var branches = manifest.RootElement.GetProperty("branches").EnumerateArray().ToArray();
            Assert.Equal(3, branches.Select(branch => branch.GetProperty("directory").GetString()).Distinct(StringComparer.OrdinalIgnoreCase).Count());
            Assert.Contains(branches, branch =>
                branch.GetProperty("ref").GetString() == "refs/heads/feature/login");
        }
    }

    [Fact]
    public async Task EmptyRepositoryIsSkippedAndTagOnlyProducesAnEmptyManifest()
    {
        Directory.CreateDirectory(root);
        var repo = Path.Combine(root, "source");
        Run("init", "--ref-format=reftable", "-b", "main", repo);
        var git = new GitProcess(GitExecutable(), root);
        Assert.Null(await GitArtifacts.CreateAsync(git, repo, Path.Combine(root, "empty"), null, (_, _) => Task.CompletedTask, Ct));
        Run("-C", repo, "-c", "user.name=Fixture", "-c", "user.email=fixture@example.test", "commit", "--allow-empty", "-m", "fixture");
        Run("-C", repo, "tag", "tag-only");
        Run("-C", repo, "update-ref", "-d", "refs/heads/main");
        var artifacts = await GitArtifacts.CreateAsync(git, repo, Path.Combine(root, "tag"), null, (_, _) => Task.CompletedTask, Ct);
        Assert.NotNull(artifacts);
        Assert.Equal(0, artifacts.BranchCount);
        Assert.NotNull(artifacts.Zip);
        using var archive = ZipFile.OpenRead(artifacts.Zip);
        Assert.Equal("_manifest.json", Assert.Single(archive.Entries).FullName);
        var restored = Path.Combine(root, "restore");
        Run("clone", "--mirror", "--ref-format=reftable", artifacts.Bundle, restored);
        Assert.Contains("refs/tags/tag-only", Run("-C", restored, "show-ref"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            foreach (var file in new DirectoryInfo(root).EnumerateFiles("*", SearchOption.AllDirectories))
                file.IsReadOnly = false;
            Directory.Delete(root, recursive: true);
        }
    }

    private static string GitExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("AZURE_BACKUP_TEST_GIT");
        if (!string.IsNullOrEmpty(configured))
            return configured;
        return Run(OperatingSystem.IsWindows() ? "where.exe" : "which", "git")
            .Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)[0];
    }

    private static string Run(params string[] arguments)
    {
        var executable = arguments[0] is "where.exe" or "which" ? arguments[0] : "git";
        var start = new ProcessStartInfo(executable == "git" ? GitExecutable() : executable) { RedirectStandardOutput = true, UseShellExecute = false };
        foreach (var value in arguments.Skip(executable == "git" ? 0 : 1))
            start.ArgumentList.Add(value);
        using var process = Process.Start(start) ?? throw new InvalidOperationException();
        var output = process.StandardOutput.ReadToEnd();
        Assert.True(process.WaitForExit(20000), "Git 未在測試期限內結束。");
        Assert.Equal(0, process.ExitCode);
        return output;
    }
}




