namespace AzureDevOpsBackup.Services.Storage;

public sealed class WorkspaceMount(string rootPath)
{
    public const string MarkerName = ".azure-devops-backup-workspace";
    public const string MarkerContents = "AzureDevOpsBackup.Workspace.v1";

    public async Task ProbeAsync(CancellationToken cancellationToken)
    {
        var root = Validate();

        // 在既有掛載內探測，不建立替代工作目錄。
        var probe = Path.Combine(root, ".probe-" + Guid.NewGuid().ToString("N"));
        var renamed = probe + ".renamed";
        var created = false;
        var moved = false;
        try
        {
            await using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write,
                             FileShare.None, 4096, FileOptions.Asynchronous))
            {
                created = true;
                await stream.WriteAsync("workspace"u8.ToArray(), cancellationToken);
                await stream.FlushAsync(cancellationToken);
            }

            File.Move(probe, renamed);
            moved = true;
            if (await File.ReadAllTextAsync(renamed, cancellationToken) != "workspace")
                throw new IOException("WorkspaceReadBackFailed");
        }
        finally
        {
            if (moved)
                File.Delete(renamed);
            else if (created)
                File.Delete(probe);
        }
    }

    public string Validate()
    {
        if (!Path.IsPathFullyQualified(rootPath))
            throw new IOException("WorkspacePathInvalid");

        var root = Path.GetFullPath(rootPath);
        var marker = Path.Combine(root, MarkerName);
        if (!Directory.Exists(root) || !File.Exists(marker))
            throw new IOException("WorkspaceMountMissing");

        var markerInfo = new FileInfo(marker);
        if ((markerInfo.Attributes & FileAttributes.ReparsePoint) != 0 ||
            markerInfo.Length != MarkerContents.Length ||
            File.ReadAllText(marker) != MarkerContents)
            throw new IOException("WorkspaceMarkerInvalid");

        return root;
    }
}

