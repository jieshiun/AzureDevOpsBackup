using AzureDevOpsBackup.Options;
using Microsoft.Extensions.Options;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Mail;

namespace AzureDevOpsBackup.Services.Notification;

public sealed record MailRecipients(string[] To, string[] Cc, string[] Bcc)
{
    public static MailRecipients Validate(IEnumerable<string> to, IEnumerable<string> cc, IEnumerable<string> bcc)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        string[] Parse(IEnumerable<string> input) => input.Select(address =>
        {
            if (address.Contains('\n') || address.Contains('\r') ||
                !MailAddress.TryCreate(address.Trim(), out var parsed) || parsed.Address != address.Trim())
                throw new ArgumentException("InvalidRecipient");
            return parsed.Address;
        }).Where(seen.Add).ToArray();

        var recipients = new MailRecipients(Parse(to), Parse(cc), Parse(bcc));
        if (recipients.To.Length == 0)
            throw new ArgumentException("RecipientRequired");
        return recipients;
    }
}

public sealed record MailResult(string State, string? ProviderId);

public interface IMailSender
{
    Task<MailResult> SendAsync(MailRecipients recipients, string subject, string body, CancellationToken ct, string? html = null);
}

public sealed class SendGridMail(HttpClient client, IOptions<SendGridOptions> options) : IMailSender
{
    public async Task<MailResult> SendAsync(MailRecipients recipients, string subject, string body, CancellationToken ct, string? html = null)
    {
        var from = options.Value;
        var people = new Dictionary<string, object> { ["to"] = recipients.To.Select(email => new { email }).ToArray() };
        if (recipients.Cc.Length > 0)
            people["cc"] = recipients.Cc.Select(email => new { email }).ToArray();
        if (recipients.Bcc.Length > 0)
            people["bcc"] = recipients.Bcc.Select(email => new { email }).ToArray();
        using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.sendgrid.com/v3/mail/send");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", from.ApiKey);
        var content = new List<object> { new { type = "text/plain", value = body } };
        if (!string.IsNullOrEmpty(html)) content.Add(new { type = "text/html", value = html });
        request.Content = JsonContent.Create(new
        {
            personalizations = new[] { people },
            from = new { email = from.FromEmail, name = from.FromName },
            subject,
            content
        });

        try
        {
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var id = response.Headers.TryGetValues("X-Message-Id", out var values) ? values.FirstOrDefault() : null;
            return new(response.StatusCode == HttpStatusCode.Accepted ? "Accepted" : "SendFailed", id);
        }
        catch (HttpRequestException) { return new("Unknown", null); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return new("Unknown", null); }
    }
}

