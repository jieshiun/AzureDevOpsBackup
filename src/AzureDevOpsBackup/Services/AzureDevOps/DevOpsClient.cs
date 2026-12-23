using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AzureDevOpsBackup.Services.AzureDevOps;

public sealed record SourceProject(Guid Id, string Name, string? State);
public sealed record SourceRepository(Guid Id, string Name, string? DefaultBranch, bool IsDisabled)
{
    public bool? HasGitRefs { get; init; }
}
public interface IDevOpsClient
{
    Task<IReadOnlyList<SourceProject>> ProjectsAsync(string organization, CancellationToken ct);
    Task<IReadOnlyList<SourceRepository>> RepositoriesAsync(string organization, Guid project, CancellationToken ct);
}

public sealed partial class DevOpsClient(HttpClient http, IDevOpsTokenProvider tokens) : IDevOpsClient
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9-]{0,49}$", RegexOptions.CultureInvariant)]
    private static partial Regex OrganizationPattern();

    public static string ParseOrganization(string value)
    {
        const string prefix = "https://dev.azure.com/";
        if (!value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("InvalidOrganizationUrl");

        var organization = value[prefix.Length..].TrimEnd('/');
        if (!OrganizationPattern().IsMatch(organization))
            throw new ArgumentException("InvalidOrganizationUrl");
        return organization.ToLowerInvariant();
    }

    public static Uri CloneUri(string organization, Guid project, Guid repository)
    {
        if (!OrganizationPattern().IsMatch(organization))
            throw new ArgumentException("InvalidOrganization");
        return new($"https://dev.azure.com/{organization}/{project:D}/_git/{repository:D}");
    }

    public Task<IReadOnlyList<SourceProject>> ProjectsAsync(string organization, CancellationToken ct) =>
        ReadAllAsync<SourceProject>(organization, "_apis/projects", ct);

    public async Task<IReadOnlyList<SourceRepository>> RepositoriesAsync(string organization, Guid project, CancellationToken ct)
    {
        var path = $"{project:D}/_apis/git/repositories";
        var repositories = await ReadAllAsync<SourceRepository>(organization, path, ct);
        var result = new List<SourceRepository>(repositories.Count);
        foreach (var repository in repositories)
        {
            var discovered = repository;
            if (!repository.IsDisabled && string.IsNullOrWhiteSpace(repository.DefaultBranch))
            {
                try
                {
                    var refs = await ReadAllAsync<JsonElement>(organization, $"{path}/{repository.Id:D}/refs", ct);
                    discovered = repository with { HasGitRefs = refs.Count > 0 };
                }
                catch (HttpRequestException ex) when (ex.StatusCode is System.Net.HttpStatusCode.Forbidden
                    or System.Net.HttpStatusCode.NotFound or System.Net.HttpStatusCode.Unauthorized)
                {
                    // 檢查不到參照時保留未知狀態。
                }
            }
            result.Add(discovered);
        }
        return result;
    }

    private async Task<IReadOnlyList<T>> ReadAllAsync<T>(string organization, string path, CancellationToken ct)
    {
        if (!OrganizationPattern().IsMatch(organization))
            throw new ArgumentException("InvalidOrganization");
        var token = await tokens.GetTokenAsync(ct);
        var rows = new List<T>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var query = cursor is null ? "" : "&continuationToken=" + Uri.EscapeDataString(cursor);
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"https://dev.azure.com/{organization}/{path}?api-version=7.1{query}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            var page = await response.Content.ReadFromJsonAsync<Page<T>>(Json, ct);
            rows.AddRange(page?.Value ?? throw new InvalidDataException("InvalidSourcePage"));
            cursor = response.Headers.TryGetValues("x-ms-continuationtoken", out var values)
                ? values.Single() : null;
            if (cursor is not null && !seen.Add(cursor))
                throw new InvalidDataException("RepeatedSourceContinuation");
        } while (!string.IsNullOrEmpty(cursor));
        return rows;
    }

    private sealed record Page<T>(T[]? Value);
}

