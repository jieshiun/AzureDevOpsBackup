using Azure;
using AzureDevOpsBackup.BackgroundServices;
using AzureDevOpsBackup.Options;
using AzureDevOpsBackup.Services.Authentication;
using AzureDevOpsBackup.Services.AzureDevOps;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Notification;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Options;

var builder = WebApplication.CreateBuilder(args);
builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = 256 * 1024);
builder.Services.AddSingleton(TimeProvider.System);
builder.Services.AddOptions<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme)
    .Configure<TimeProvider>((options, clock) => options.TimeProvider = clock);
builder.Services.AddScoped<OperationAuditFilter>();
builder.Services.AddControllersWithViews(options =>
{
    options.Filters.Add(new AutoValidateAntiforgeryTokenAttribute());
    options.Filters.AddService<OperationAuditFilter>();
});
builder.Services.Configure<ApiBehaviorOptions>(options =>
{
    options.InvalidModelStateResponseFactory = context => new BadRequestObjectResult(new ProblemDetails
    {
        Status = 400,
        Title = "輸入格式不正確。",
        Extensions = { ["code"] = "InvalidInput", ["traceId"] = context.HttpContext.TraceIdentifier }
    });
});
builder.Services.AddAntiforgery(options =>
{
    options.HeaderName = "X-CSRF-Token";
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
});
builder.Services.AddAuthorizationBuilder().SetFallbackPolicy(new AuthorizationPolicyBuilder()
    .RequireAuthenticatedUser().Build());

builder.Services.AddOptions<AuthenticationOptions>().BindConfiguration("Authentication").ValidateDataAnnotations()
    .Validate(value => !string.IsNullOrEmpty(value.Password), "AuthenticationPasswordRequired").ValidateOnStart();
builder.Services.AddOptions<StorageOptions>().BindConfiguration("Storage").ValidateDataAnnotations()
    .Validate(value => IsStorageKey(value.AccountKey), "StorageAccountKeyInvalid")
    .Validate(value => Path.IsPathFullyQualified(value.WorkspacePath), "WorkspacePathInvalid").ValidateOnStart();
builder.Services.AddOptions<GitOptions>().BindConfiguration("Git").ValidateDataAnnotations()
    .Validate(value => Path.IsPathFullyQualified(value.ExecutablePath), "GitExecutablePathInvalid").ValidateOnStart();
builder.Services.AddOptions<SendGridOptions>().BindConfiguration("SendGrid").ValidateDataAnnotations().ValidateOnStart();
builder.Services.AddOptions<AppOptions>().BindConfiguration("App").ValidateDataAnnotations()
    .Validate(value => Uri.TryCreate(value.PublicBaseUrl, UriKind.Absolute, out var uri) &&
        uri.Scheme == "https" && uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0,
        "PublicBaseUrlInvalid").ValidateOnStart();

builder.Services.AddSingleton<BackupStorage>();
builder.Services.AddDataProtection().SetApplicationName("AzureDevOpsBackup");
builder.Services.AddOptions<Microsoft.AspNetCore.DataProtection.KeyManagement.KeyManagementOptions>()
    .Configure<BackupStorage>((options, storage) =>
        options.XmlRepository = new AzureKeyRing(storage.Control.GetBlobClient("data-protection/keyring.xml")));
builder.Services.AddSingleton<Administrator>();
builder.Services.AddScoped<AdminCookieEvents>();
builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(options =>
{
    options.Cookie.Name = "__Host-AzureDevOpsBackup";
    options.Cookie.Path = "/";
    options.Cookie.HttpOnly = true;
    options.Cookie.SameSite = SameSiteMode.Lax;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.LoginPath = "/account/login";
    options.ExpireTimeSpan = TimeSpan.FromMinutes(30);
    options.SlidingExpiration = true;
    options.EventsType = typeof(AdminCookieEvents);
});

builder.Services.AddSingleton<IDevOpsTokenProvider, ManagedIdentityDevOpsTokenProvider>();
builder.Services.AddHttpClient<IDevOpsClient, DevOpsClient>().ConfigurePrimaryHttpMessageHandler(SafeHandler).RemoveAllLoggers();
builder.Services.AddHttpClient<IMailSender, SendGridMail>().ConfigurePrimaryHttpMessageHandler(SafeHandler).RemoveAllLoggers();
builder.Services.AddSingleton(sp => new JobWorkspace(sp.GetRequiredService<IOptions<StorageOptions>>().Value.WorkspacePath));
builder.Services.AddScoped<Discovery>();
builder.Services.AddScoped<JobStore>();
builder.Services.AddScoped<BackupBlobs>();
builder.Services.AddScoped<IBackupBlobs>(sp => sp.GetRequiredService<BackupBlobs>());
builder.Services.AddScoped<PairTransfer>();
builder.Services.AddScoped<LeaseManager>();
builder.Services.AddScoped<BackupWorker>();
builder.Services.AddScoped<SystemConfiguration>();
builder.Services.AddScoped<Scheduling>();
builder.Services.AddScoped<Maintenance>();
builder.Services.AddScoped<WorkspaceDiagnostics>();
builder.Services.AddScoped<Notifications>();
builder.Services.AddHostedService<DispatchLoop>();
builder.Services.AddHostedService<WorkerLoop>();
builder.Services.AddHostedService<ScheduleLoop>();
builder.Services.AddHostedService<MaintenanceLoop>();
builder.Services.AddHostedService<MailLoop>();

var app = builder.Build();
app.Use(async (context, next) =>
{
    context.Response.Headers["Referrer-Policy"] = "no-referrer";
    context.Response.Headers["X-Content-Type-Options"] = "nosniff";
    try
    {
        await next();
    }
    catch (Exception exception) when (!context.Response.HasStarted && !context.RequestAborted.IsCancellationRequested)
    {
        var (status, code) = exception switch
        {
            RequestFailedException { Status: 409 or 412 } => (409, "StorageConflict"),
            RequestFailedException or HttpRequestException or IOException => (503, "DependencyUnavailable"),
            ArgumentException or FormatException => (400, "InvalidInput"),
            _ => (500, "UnexpectedError")
        };
        app.Logger.LogWarning("HTTP {Status}，代碼 {Code}，追蹤 {TraceId}", status, code, context.TraceIdentifier);
        await Results.Problem(statusCode: status, title: status == 409 ? "資料已變更，請重新讀取。" : "無法完成要求。",
            extensions: new Dictionary<string, object?> { ["code"] = code, ["traceId"] = context.TraceIdentifier })
            .ExecuteAsync(context);
    }
});
app.UseHsts();
app.UseHttpsRedirection();
app.UseStaticFiles();
app.UseRouting();
app.UseAuthentication();
app.UseAuthorization();
app.MapControllers();
app.Run();

static HttpMessageHandler SafeHandler() => new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };

static bool IsStorageKey(string value)
{
    Span<byte> buffer = stackalloc byte[128];
    return Convert.TryFromBase64String(value, buffer, out var bytes) && bytes > 0;
}

public partial class Program;





