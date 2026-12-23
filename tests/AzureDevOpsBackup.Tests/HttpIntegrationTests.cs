using System.Net.Http.Json;
using Azure.Core.Pipeline;
using Azure.Data.Tables;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using AzureDevOpsBackup.Options;
using AzureDevOpsBackup.Services.AzureDevOps;
using AzureDevOpsBackup.Services.Notification;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using System.Net;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace AzureDevOpsBackup.Tests;

public sealed partial class HttpIntegrationTests
{
    [Fact]
    public async Task DevOpsClientReadsContinuationPagesAndRejectsRedirect()
    {
        var seen = new List<Uri>();
        using var http = new HttpClient(new Handler((request, _) =>
        {
            Assert.Equal("dev.azure.com", request.RequestUri!.Host);
            Assert.Equal("fixture-token", request.Headers.Authorization?.Parameter);
            seen.Add(request.RequestUri);
            if (request.RequestUri.AbsolutePath.Contains("bad"))
                return new HttpResponseMessage(HttpStatusCode.Redirect);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new
                {
                    value = new[] { new { id = Guid.NewGuid(), name = seen.Count == 1 ? "First" : "Second", state = "wellFormed" } }
                })
            };
            if (seen.Count == 1)
                response.Headers.Add("x-ms-continuationtoken", "x+y");
            return response;
        }));
        var client = new DevOpsClient(http, new TestToken());
        var projects = await client.ProjectsAsync("sample", default);
        Assert.Equal(new[] { "First", "Second" }, projects.Select(project => project.Name));
        Assert.Contains("continuationToken=x%2By", seen[1].Query);
        await Assert.ThrowsAsync<HttpRequestException>(() => client.ProjectsAsync("bad", default));
        Assert.Throws<ArgumentException>(() => DevOpsClient.ParseOrganization("https://dev.azure.com@example.test/sample"));
    }

    [Fact]
    public async Task SendGridPayloadKeepsBccInEnvelopeAndRecordsAcceptanceOrFailure()
    {
        var accepted = true;
        var report = BackupMail.Create("每日備份報告", [("新增備份容量", BackupMail.Size(24174529943)),
            ("累計耗時", BackupMail.Duration(14869)), ("儲存庫", "<sample> & API")],
            "https://example.test/?page=history");
        Assert.Contains("24.17 GB", report.Text);
        Assert.Contains("4 小時 7 分 49 秒", report.Text);
        Assert.Contains("&lt;sample&gt; &amp; API", report.Html);
        Assert.DoesNotContain("<sample>", report.Html);
        using var handler = new Handler((request, body) =>
        {
            Assert.Equal("api.sendgrid.com", request.RequestUri!.Host);
            using var json = System.Text.Json.JsonDocument.Parse(body!);
            var personalization = json.RootElement.GetProperty("personalizations")[0];
            Assert.Equal("a@example.test", personalization.GetProperty("to")[0].GetProperty("email").GetString());
            Assert.Equal("c@example.test", personalization.GetProperty("cc")[0].GetProperty("email").GetString());
            Assert.Equal("b@example.test", personalization.GetProperty("bcc")[0].GetProperty("email").GetString());
            var content = json.RootElement.GetProperty("content");
            Assert.DoesNotContain("b@example.test", content.GetRawText());
            Assert.Equal(accepted ? 2 : 1, content.GetArrayLength());
            Assert.Equal("text/plain", content[0].GetProperty("type").GetString());
            if (accepted)
            {
                Assert.Equal(report.Text, content[0].GetProperty("value").GetString());
                Assert.Equal("text/html", content[1].GetProperty("type").GetString());
                Assert.Equal(report.Html, content[1].GetProperty("value").GetString());
            }
            var response = new HttpResponseMessage(accepted ? HttpStatusCode.Accepted : HttpStatusCode.BadRequest);
            if (accepted)
                response.Headers.Add("X-Message-Id", "local-fixture");
            return response;
        });
        using var http = new HttpClient(handler);
        var service = new SendGridMail(http, Microsoft.Extensions.Options.Options.Create(new SendGridOptions
        {
            ApiKey = "fixture", FromEmail = "from@example.test", FromName = "Test fixture"
        }));
        var participants = MailRecipients.Validate([" a@example.test "], ["A@example.test", "c@example.test"], ["b@example.test"]);
        Assert.Equal(new MailResult("Accepted", "local-fixture"), await service.SendAsync(participants, "subject", report.Text, default, report.Html));
        accepted = false;
        Assert.Equal("SendFailed", (await service.SendAsync(participants, "subject", "body", default)).State);
        Assert.Throws<ArgumentException>(() => MailRecipients.Validate(["bad\n@example.test"], [], []));
    }

    [Fact]
    public async Task MvcEnforcesLoginAndCsrfAndDoesNotAuditCredentials()
    {
        var audits = new List<string>();
        var clock = new TestClock();
        using var http = new HttpClient(new Handler((request, body) =>
        {
            Assert.EndsWith("/AuditLogs", request.RequestUri!.AbsolutePath);
            audits.Add(body!);
            return new(HttpStatusCode.NoContent);
        }));
        var table = new TableServiceClient(new Uri("https://local.test"), new TableSharedKeyCredential("fixture", Convert.ToBase64String(new byte[32])),
            new TableClientOptions { Transport = new HttpClientTransport(http) });
        var store = new BackupStorage(table, new BlobContainerClient(new Uri("https://local.test/backups")),
            new BlobContainerClient(new Uri("https://local.test/control")), new QueueClient(new Uri("https://local.test/backup-jobs")));
        using var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Authentication:Username"] = "operator",
                ["Authentication:Password"] = " literal-test-password ",
                ["Storage:AccountName"] = "fixture",
                ["Storage:AccountKey"] = Convert.ToBase64String(new byte[32]),
                ["Storage:WorkspacePath"] = Path.GetTempPath(),
                ["Git:ExecutablePath"] = Path.Combine(Path.GetTempPath(), "git.exe"),
                ["SendGrid:ApiKey"] = "fixture",
                ["SendGrid:FromEmail"] = "fixture@example.test",
                ["SendGrid:FromName"] = "Fixture",
                ["App:PublicBaseUrl"] = "https://localhost"
            }));
            builder.ConfigureServices(services =>
            {
                foreach (var descriptor in services.Where(descriptor => descriptor.ServiceType == typeof(IHostedService) &&
                    descriptor.ImplementationType?.Namespace == "AzureDevOpsBackup.BackgroundServices").ToArray())
                    services.Remove(descriptor);
                services.RemoveAll<BackupStorage>();
                services.RemoveAll<TimeProvider>();
                services.AddSingleton<TimeProvider>(clock);
                services.AddSingleton(store);
                services.PostConfigure<KeyManagementOptions>(value => value.XmlRepository = new LocalKeyRing());
            });
        });
        using var client = factory.CreateClient(new() { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false });
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/jobs")).StatusCode);
        var page = await client.GetStringAsync("/account/login");
        var token = Antiforgery().Match(page).Groups[1].Value;
        Assert.NotEmpty(token);
        var values = new Dictionary<string, string>
        {
            ["username"] = "operator", ["password"] = "literal-test-password", ["returnUrl"] = "https://elsewhere.test"
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/account/login", new FormUrlEncodedContent(values))).StatusCode);
        values["__RequestVerificationToken"] = WebUtility.HtmlDecode(token);
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync("/account/login", new FormUrlEncodedContent(values))).StatusCode);
        values["password"] = " literal-test-password ";
        using var login = await client.PostAsync("/account/login", new FormUrlEncodedContent(values));
        Assert.Equal(HttpStatusCode.Redirect, login.StatusCode);
        Assert.Equal("/", login.Headers.Location?.OriginalString);
        var cookie = Assert.Single(login.Headers.GetValues("Set-Cookie"), value => value.StartsWith("__Host-AzureDevOpsBackup"));
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsync("/account/logout", new FormUrlEncodedContent([]))).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(25));
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/")).StatusCode);
        clock.Advance(TimeSpan.FromMinutes(31));
        Assert.Equal(HttpStatusCode.Redirect, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(2, audits.Count);
        Assert.All(audits, audit => Assert.DoesNotContain("literal-test-password", audit));
    }

    [GeneratedRegex("name=\"__RequestVerificationToken\"[^>]*value=\"([^\"]+)\"")]
    private static partial Regex Antiforgery();

    private sealed class Handler(Func<HttpRequestMessage, string?, HttpResponseMessage> response) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            response(request, request.Content is null ? null : await request.Content.ReadAsStringAsync(ct));
    }

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset current = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => current;
        public void Advance(TimeSpan elapsed) => current += elapsed;
    }

    private sealed class TestToken : IDevOpsTokenProvider
    {
        public ValueTask<string> GetTokenAsync(CancellationToken cancellationToken) => ValueTask.FromResult("fixture-token");
    }

    private sealed class LocalKeyRing : IXmlRepository
    {
        private readonly List<XElement> elements = [];
        public IReadOnlyCollection<XElement> GetAllElements() => elements.ToArray();
        public void StoreElement(XElement element, string friendlyName) => elements.Add(new XElement(element));
    }
}





