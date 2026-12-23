using System.ComponentModel.DataAnnotations;

namespace AzureDevOpsBackup.Options;

public sealed class AuthenticationOptions
{
    [Required] public string Username { get; set; } = "";
    public string Password { get; set; } = "";
}

public sealed class StorageOptions
{
    [Required, RegularExpression("^[a-z0-9]{3,24}$")]
    public string AccountName { get; set; } = "";
    [Required] public string AccountKey { get; set; } = "";
    [Required] public string WorkspacePath { get; set; } = "";
}

public sealed class GitOptions
{
    [Required] public string ExecutablePath { get; set; } = "";
}

public sealed class SendGridOptions
{
    [Required] public string ApiKey { get; set; } = "";
    [Required, EmailAddress] public string FromEmail { get; set; } = "";
    [Required] public string FromName { get; set; } = "";
}

public sealed class AppOptions
{
    [Required] public string PublicBaseUrl { get; set; } = "";
}
