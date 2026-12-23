using Azure.Core;
using Azure.Identity;

namespace AzureDevOpsBackup.Services.AzureDevOps;

public interface IDevOpsTokenProvider
{
    ValueTask<string> GetTokenAsync(CancellationToken cancellationToken);
}

public sealed class ManagedIdentityDevOpsTokenProvider : IDevOpsTokenProvider
{
    private static readonly TokenRequestContext Context =
        new(["499b84ac-1321-427f-aa17-267ca6975798/.default"]);

    private readonly ManagedIdentityCredential credential = new(ManagedIdentityId.SystemAssigned);

    public async ValueTask<string> GetTokenAsync(CancellationToken cancellationToken)
    {
        var token = await credential.GetTokenAsync(Context, cancellationToken);
        return token.Token;
    }
}
