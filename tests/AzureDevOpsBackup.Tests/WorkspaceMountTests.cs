using AzureDevOpsBackup.Services.Storage;

namespace AzureDevOpsBackup.Tests;

public sealed class WorkspaceMountTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task MissingMountDoesNotCreateLocalDirectory()
    {
        var error = await Assert.ThrowsAsync<IOException>(
            () => new WorkspaceMount(root).ProbeAsync(TestContextToken));
        Assert.Equal("WorkspaceMountMissing", error.Message);
        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public async Task ExistingDirectoryWithoutMarkerIsRejected()
    {
        Directory.CreateDirectory(root);
        await Assert.ThrowsAsync<IOException>(() => new WorkspaceMount(root).ProbeAsync(TestContextToken));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
    }

    [Fact]
    public async Task MarkedDirectorySupportsReadWriteRenameAndCleanup()
    {
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, WorkspaceMount.MarkerName);
        await File.WriteAllTextAsync(marker, WorkspaceMount.MarkerContents, TestContextToken);

        await new WorkspaceMount(root).ProbeAsync(TestContextToken);

        Assert.Equal(marker, Assert.Single(Directory.EnumerateFileSystemEntries(root)));
    }

    [Fact]
    public async Task JobCleanupRemovesReadOnlyGitObjectsAndStaysBelowTheMarker()
    {
        Directory.CreateDirectory(root);
        var marker = Path.Combine(root, WorkspaceMount.MarkerName);
        await File.WriteAllTextAsync(marker, WorkspaceMount.MarkerContents, TestContextToken);
        var id = Guid.NewGuid().ToString("N");
        var workspace = new JobWorkspace(root);
        var path = await workspace.CreateAsync(id, TestContextToken);
        var gitObject = new FileInfo(Path.Combine(path, "object"));
        await File.WriteAllTextAsync(gitObject.FullName, "fixture", TestContextToken);
        if (OperatingSystem.IsWindows())
            gitObject.IsReadOnly = true;

        workspace.Delete(id);

        Assert.False(Directory.Exists(path));
        Assert.True(File.Exists(marker));
        Directory.Delete(Path.Combine(root, "jobs"));
    }

    public void Dispose()
    {
        if (Directory.Exists(root))
        {
            foreach (var file in Directory.EnumerateFiles(root))
                File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static CancellationToken TestContextToken => CancellationToken.None;
}

