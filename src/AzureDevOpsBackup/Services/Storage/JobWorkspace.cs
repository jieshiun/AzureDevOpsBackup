namespace AzureDevOpsBackup.Services.Storage;

public sealed class JobWorkspace(string root)
{
    public async Task<string> CreateAsync(string id, CancellationToken ct)
    {
        await new WorkspaceMount(root).ProbeAsync(ct);
        var path = GetPath(id);
        var parent = Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        RejectLink(parent);
        if (Directory.Exists(path))
            throw new IOException("WorkspaceJobExists");
        Directory.CreateDirectory(path);
        return path;
    }

    public void Delete(string id)
    {
        new WorkspaceMount(root).Validate();
        var path = GetPath(id);
        if (!Directory.Exists(path))
            return;
        RejectLink(new DirectoryInfo(Path.GetDirectoryName(path)!));
        RemoveTree(new DirectoryInfo(path));
    }

    private string GetPath(string id)
    {
        if (!Guid.TryParseExact(id, "N", out _) || !Path.IsPathFullyQualified(root))
            throw new IOException("InvalidWorkspaceJobPath");
        return Path.Combine(root, "jobs", id);
    }

    private static void RemoveTree(DirectoryInfo directory)
    {
        RejectLink(directory);
        foreach (var child in directory.EnumerateFileSystemInfos())
        {
            RejectLink(child);
            if (child is DirectoryInfo subdirectory)
                RemoveTree(subdirectory);
            else
            {
                if (child is FileInfo file && file.IsReadOnly)
                    file.IsReadOnly = false;
                child.Delete();
            }
        }
        directory.Delete();
    }

    private static void RejectLink(FileSystemInfo node)
    {
        if ((node.Attributes & FileAttributes.ReparsePoint) != 0)
            throw new IOException("WorkspaceLinkRejected");
    }
}




