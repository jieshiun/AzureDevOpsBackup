using System.Diagnostics;
using System.Text;

namespace AzureDevOpsBackup.Services.Git;

internal sealed class GitCommandException(int exitCode, string diagnostic) : IOException("GitCommandFailed")
{
    public string Detail { get; } = string.IsNullOrWhiteSpace(diagnostic)
        ? $"Git 結束代碼 {exitCode}"
        : $"Git 結束代碼 {exitCode}\n{diagnostic}";
}

public sealed class GitProcess(string executable, string workspace)
{
    public async Task<T> RunAsync<T>(IEnumerable<string> arguments,
        Func<Process, CancellationToken, Task<T>> read, CancellationToken ct, string? token = null)
    {
        if (!Path.IsPathFullyQualified(executable))
            throw new IOException("GitExecutablePathInvalid");
        var start = new ProcessStartInfo(executable)
        {
            WorkingDirectory = workspace,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);

        start.Environment.Clear();
        foreach (var name in new[] { "SystemRoot", "WINDIR", "COMSPEC", "SystemDrive" })
        {
            if (Environment.GetEnvironmentVariable(name) is { } value)
                start.Environment[name] = value;
        }
        var temp = Path.Combine(workspace, "tmp");
        var home = Path.Combine(workspace, "home");
        Directory.CreateDirectory(temp);
        Directory.CreateDirectory(home);
        foreach (var name in new[] { "TEMP", "TMP", "TMPDIR" })
            start.Environment[name] = temp;
        foreach (var name in new[] { "HOME", "USERPROFILE", "XDG_CONFIG_HOME" })
            start.Environment[name] = home;
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GCM_INTERACTIVE"] = "Never";
        start.Environment["GIT_ALLOW_PROTOCOL"] = "https";
        start.Environment["LC_ALL"] = "C";
        if (token is not null)
            start.Environment["GIT_AUTH_HEADER"] = "Authorization: Bearer " + token;

        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(start) ?? throw new IOException("GitStartFailed");
        using var cancellation = ct.Register(() => Stop(process));
        var drain = ReadDiagnosticsAsync(process.StandardError, token);
        try
        {
            var result = await read(process, ct);
            await process.WaitForExitAsync(ct);
            var diagnostic = await drain;
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
                throw new GitCommandException(process.ExitCode, diagnostic);
            return result;
        }
        finally
        {
            Stop(process);
            await process.WaitForExitAsync();
            await drain;
        }
    }

    public Task<byte[]> BytesAsync(IEnumerable<string> arguments, CancellationToken ct, string? token = null) =>
        RunAsync(arguments, async (process, cancellationToken) =>
        {
            process.StandardInput.Close();
            using var result = new MemoryStream();
            await process.StandardOutput.BaseStream.CopyToAsync(result, cancellationToken);
            return result.ToArray();
        }, ct, token);

    private static async Task<string> ReadDiagnosticsAsync(StreamReader stderr, string? token)
    {
        const int limit = 4096;
        var diagnostic = new StringBuilder();
        var buffer = new char[1024];
        var truncated = false;
        int read;
        while ((read = await stderr.ReadAsync(buffer.AsMemory())) != 0)
        {
            var retained = Math.Min(read, limit - diagnostic.Length);
            diagnostic.Append(buffer, 0, retained);
            truncated |= retained < read;
        }

        var output = diagnostic.ToString();
        if (truncated)
        {
            // Discard the partial line, which may end in a partial credential.
            output = output[..(output.LastIndexOf('\n') + 1)];
        }
        if (!string.IsNullOrEmpty(token))
            output = output.Replace(token, "[已遮蔽]", StringComparison.Ordinal);
        output = output.Trim();
        return truncated ? (output + "\n（Git 錯誤輸出已截斷）").TrimStart() : output;
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
    }
}

