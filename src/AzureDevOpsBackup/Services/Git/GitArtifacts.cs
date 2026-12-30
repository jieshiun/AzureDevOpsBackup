using AzureDevOpsBackup.Services.AzureDevOps;
using System.Buffers;
using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace AzureDevOpsBackup.Services.Git;

public sealed record ArtifactPair(string Bundle, string? Zip, int BranchCount);

public static class GitArtifacts
{
    private static readonly UTF8Encoding Utf8 = new(false, true);

    public static Task<byte[]> CloneAsync(GitProcess git, string organization, Guid project, Guid repository,
        string mirror, string token, CancellationToken ct)
    {
        var url = DevOpsClient.CloneUri(organization, project, repository);
        return git.BytesAsync(["--config-env=http.extraheader=GIT_AUTH_HEADER", "-c", "credential.helper=",
            "-c", "http.followRedirects=false", "clone", "--mirror", "--ref-format=reftable", "--", url.AbsoluteUri, mirror], ct, token);
    }

    public static async Task<ArtifactPair?> CreateAsync(GitProcess git, string mirror, string output,
        string? defaultRef, Func<string, CancellationToken, Task> phase, CancellationToken ct, bool backupZip = true)
    {
        var safeDirectory = MirrorSafeDirectory(mirror);
        string[] MirrorCommand(params string[] args) => ["-c", safeDirectory, "-C", mirror, .. args];

        var refs = Utf8.GetString(await git.BytesAsync(
            MirrorCommand("for-each-ref", "--format=%(objectname)%09%(refname)"), ct));
        if (refs.Length == 0)
            return null;

        var entries = refs.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t', 2)).ToArray();
        if (entries.Any(entry => entry.Length != 2 || !IsOid(entry[0]) ||
            !entry[1].StartsWith("refs/", StringComparison.Ordinal)))
            throw new InvalidDataException("InvalidGitRefs");
        Directory.CreateDirectory(output);
        var bundle = Path.Combine(output, "repository.bundle");
        var zip = Path.Combine(output, "repository.zip");
        await phase("Bundle", ct);
        await git.BytesAsync(MirrorCommand("bundle", "create", bundle, "--all"), ct);

        if (!backupZip)
            return new(bundle, null, entries.Count(e => e[1].StartsWith("refs/heads/", StringComparison.Ordinal)));

        await phase("Zip", ct);
        var branches = new List<BranchManifest>();
        var assignedBranches = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["_manifest.json"] = ""
        };

        await using var file = new FileStream(zip, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, true);
        using var archive = new ZipArchive(file, ZipArchiveMode.Create, leaveOpen: true);
        await git.RunAsync(MirrorCommand("cat-file", "--batch"), async (process, cancellationToken) =>
        {
            var input = process.StandardInput;
            var stream = process.StandardOutput.BaseStream;
            var buffer = ArrayPool<byte>.Shared.Rent(65536);
            try
            {
                foreach (var entry in entries.Where(e => e[1].StartsWith("refs/heads/", StringComparison.Ordinal)))
                {
                    var directory = Unique(entry[1][11..], assignedBranches);
                    archive.CreateEntry(directory + "/");
                    var paths = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
                    var mapping = new List<PathManifest>();
                    var tree = Utf8.GetString(await git.BytesAsync(
                        MirrorCommand("ls-tree", "-rz", "--full-tree", entry[0]), cancellationToken));
                    foreach (var item in tree.Split('\0', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var tab = item.IndexOf('\t');
                        if (tab < 0)
                            throw new InvalidDataException("InvalidGitTree");
                        var header = item[..tab].Split(' ');
                        var original = item[(tab + 1)..];
                        if (header.Length != 3 || !IsOid(header[2]))
                            throw new InvalidDataException("InvalidGitTree");

                        var alias = EncodePath(original, paths);
                        var mode = header[0];
                        if (mode == "160000" && header[1] == "commit")
                        {
                            mapping.Add(new(original, alias, mode, header[2]));
                            continue;
                        }
                        if (header[1] != "blob" || mode is not ("100644" or "100755" or "120000"))
                            throw new InvalidDataException("UnsupportedGitMode");

                        if (alias != original || mode != "100644")
                            mapping.Add(new(original, alias, mode, header[2]));
                        await input.WriteLineAsync(header[2].AsMemory(), cancellationToken);
                        await input.FlushAsync(cancellationToken);
                        var response = await ReadLineAsync(stream, cancellationToken);
                        var parts = response.Split(' ');
                        if (parts.Length != 3 || parts[0] != header[2] || parts[1] != "blob" ||
                            !long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var remaining))
                            throw new InvalidDataException("InvalidGitBlob");
                        await using var target = archive.CreateEntry(directory + "/" + alias).Open();
                        while (remaining > 0)
                        {
                            var count = (int)Math.Min(buffer.Length, remaining);
                            await stream.ReadExactlyAsync(buffer.AsMemory(0, count), cancellationToken);
                            await target.WriteAsync(buffer.AsMemory(0, count), cancellationToken);
                            remaining -= count;
                        }
                        await stream.ReadExactlyAsync(buffer.AsMemory(0, 1), cancellationToken);
                        if (buffer[0] != '\n')
                            throw new InvalidDataException("InvalidGitBlobTerminator");
                    }
                    branches.Add(new(entry[1], directory, entry[0], mapping));
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
                input.Close();
            }
            return branches.Count;
        }, ct);

        await using (var manifest = archive.CreateEntry("_manifest.json").Open())
            await JsonSerializer.SerializeAsync(manifest, new { defaultRef, branches },
                new JsonSerializerOptions(JsonSerializerDefaults.Web), ct);
        return new(bundle, zip, branches.Count);
    }

    internal static string MirrorSafeDirectory(string mirror)
    {
        var path = Path.GetFullPath(mirror);
        if (OperatingSystem.IsWindows())
        {
            path = path.Replace('\\', '/');
            if (path.StartsWith("//?/UNC/", StringComparison.OrdinalIgnoreCase))
                path = "//" + path[8..];
            // Git for Windows uses this prefix for absolute UNC config paths.
            if (path.StartsWith("//", StringComparison.Ordinal))
                path = "%(prefix)/" + path;
        }
        return "safe.directory=" + path;
    }

    private static bool IsOid(string value) =>
        value.Length is 40 or 64 && value.All(c => char.IsAsciiHexDigitLower(c));

    private static async Task<string> ReadLineAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[128];
        for (var index = 0; index < buffer.Length; index++)
        {
            await stream.ReadExactlyAsync(buffer.AsMemory(index, 1), ct);
            if (buffer[index] == '\n')
                return Encoding.ASCII.GetString(buffer, 0, index);
        }
        throw new InvalidDataException("InvalidGitBlobHeader");
    }

    private static string EncodePath(string path, Dictionary<string, Dictionary<string, string>> scope)
    {
        var parent = "";
        var encoded = new List<string>();
        foreach (var segment in path.Split('/'))
        {
            if (!scope.TryGetValue(parent, out var siblings))
            {
                siblings = new(StringComparer.OrdinalIgnoreCase);
                scope.Add(parent, siblings);
            }
            encoded.Add(Unique(segment, siblings));
            parent += "/" + segment;
        }
        return string.Join('/', encoded);
    }

    public static string EncodeSegment(string value)
    {
        if (value.Length == 0)
            throw new InvalidDataException("EmptyPathSegment");
        var builder = new StringBuilder();
        var stem = value.Split('.')[0];
        var reserved = stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase) ||
            (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) && char.IsAsciiDigit(stem[3]));
        var bytes = Utf8.GetBytes(value);
        for (var i = 0; i < bytes.Length; i++)
        {
            var c = (char)bytes[i];
            if ((char.IsAsciiLetterOrDigit(c) || c is '-' or '_' || (c == '.' && i < bytes.Length - 1))
                && !(reserved && i == 0))
                builder.Append(c);
            else
                builder.Append('%').Append(bytes[i].ToString("X2", CultureInfo.InvariantCulture));
        }
        return builder.ToString();
    }

    private static string Unique(string original, Dictionary<string, string> siblings)
    {
        var candidate = EncodeSegment(original);
        var hash = Storage.BackupStorage.Key(original);
        if (candidate.Length > 180)
            candidate = candidate[..180] + "~" + hash;
        var baseName = candidate;
        for (var suffix = 0; siblings.TryGetValue(candidate, out var prior); suffix++)
        {
            if (prior == original)
                return candidate;
            candidate = baseName + "~" + hash + "-" + suffix.ToString(CultureInfo.InvariantCulture);
        }
        siblings.Add(candidate, original);
        return candidate;
    }

    private sealed record BranchManifest(string Ref, string Directory, string Oid, List<PathManifest> Paths);
    private sealed record PathManifest(string Original, string Path, string Mode, string Oid);
}


