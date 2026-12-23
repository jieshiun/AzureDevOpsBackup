using AzureDevOpsBackup.Services.Authentication;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AzureDevOpsBackup.Controllers;

[Route("account")]
public sealed class AccountController(Administrator administrator, BackupStorage storage, TimeProvider clock) : Controller
{
    [AllowAnonymous, HttpGet("login")]
    public IActionResult Login(string? returnUrl) => View("Login", Url.IsLocalUrl(returnUrl) ? returnUrl : "/");

    [AllowAnonymous, HttpPost("login")]
    public async Task<IActionResult> Login(string? username, string? password, string? returnUrl, CancellationToken ct)
    {
        var success = administrator.Matches(username ?? "", password ?? "");
        await storage.AuditAsync(clock.GetUtcNow(), "Login", "administrator", success ? "Succeeded" : "Rejected",
            HttpContext.TraceIdentifier, ct, success ? administrator.Name : "Anonymous", HttpContext.Connection.RemoteIpAddress?.ToString());
        if (!success)
        {
            ModelState.AddModelError("", "帳號或密碼錯誤。");
            return Login(returnUrl);
        }
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, administrator.Principal());
        return LocalRedirect(Url.IsLocalUrl(returnUrl) ? returnUrl! : "/");
    }

    [HttpPost("logout")]
    public async Task<IActionResult> Logout(CancellationToken ct)
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        await storage.AuditAsync(clock.GetUtcNow(), "Logout", "administrator", "Succeeded",
            HttpContext.TraceIdentifier, ct, administrator.Name, HttpContext.Connection.RemoteIpAddress?.ToString());
        return RedirectToAction(nameof(Login));
    }
}

