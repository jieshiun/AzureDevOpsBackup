using Microsoft.AspNetCore.Authentication;
using AzureDevOpsBackup.Options;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.Extensions.Options;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;

namespace AzureDevOpsBackup.Services.Authentication;

public sealed class Administrator(IOptionsMonitor<AzureDevOpsBackup.Options.AuthenticationOptions> configuration, IOptions<StorageOptions> storage)
{
    public string Name => configuration.CurrentValue.Username;
    public bool Matches(string username, string password)
    {
        var options = configuration.CurrentValue;
        return Equal(username, options.Username) & Equal(password, options.Password);
    }

    public string TicketVersion()
    {
        var options = configuration.CurrentValue;
        var hash = HMACSHA256.HashData(Convert.FromBase64String(storage.Value.AccountKey),
            Encoding.UTF8.GetBytes(options.Username.Length + ":" + options.Username + options.Password));
        return Convert.ToHexString(hash);
    }

    public static bool Equal(string left, string right) =>
        CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(left)),
            SHA256.HashData(Encoding.UTF8.GetBytes(right)));

    public ClaimsPrincipal Principal() => new(new ClaimsIdentity([
        new(ClaimTypes.NameIdentifier, "administrator"), new(ClaimTypes.Name, Name),
        new("credential_version", TicketVersion())
    ], CookieAuthenticationDefaults.AuthenticationScheme));
}

public sealed class AdminCookieEvents(Administrator administrator) : CookieAuthenticationEvents
{
    public override Task CheckSlidingExpiration(CookieSlidingExpirationContext context)
    {
        context.ShouldRenew = context.ElapsedTime > TimeSpan.Zero;
        return Task.CompletedTask;
    }

    public override Task ValidatePrincipal(CookieValidatePrincipalContext context)
    {
        var version = context.Principal?.FindFirst("credential_version")?.Value;
        if (version is null || !Administrator.Equal(version, administrator.TicketVersion()))
            context.RejectPrincipal();
        return Task.CompletedTask;
    }

    public override Task RedirectToLogin(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
            return base.RedirectToLogin(context);
        return Results.Problem(statusCode: 401, title: "請先登入。", extensions:
            new Dictionary<string, object?> { ["code"] = "LoginRequired", ["traceId"] = context.HttpContext.TraceIdentifier })
            .ExecuteAsync(context.HttpContext);
    }

    public override Task RedirectToAccessDenied(RedirectContext<CookieAuthenticationOptions> context)
    {
        if (!context.Request.Path.StartsWithSegments("/api"))
            return base.RedirectToAccessDenied(context);
        return Results.Problem(statusCode: 403, title: "拒絕存取。", extensions:
            new Dictionary<string, object?> { ["code"] = "AccessDenied", ["traceId"] = context.HttpContext.TraceIdentifier })
            .ExecuteAsync(context.HttpContext);
    }
}




