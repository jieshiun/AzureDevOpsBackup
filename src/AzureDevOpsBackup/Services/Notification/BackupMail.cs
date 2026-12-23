using System.Globalization;
using System.Net;

namespace AzureDevOpsBackup.Services.Notification;

internal sealed record BackupMail(string Text, string Html)
{
    public static BackupMail Create(string title, IReadOnlyList<(string Label, string Value)> fields,
        string? link = null, string? notice = null, string? detailHeading = null, IReadOnlyList<string>? details = null)
    {
        static string Encode(string value) => WebUtility.HtmlEncode(value);

        var lines = new List<string> { title, "" };
        if (notice is not null) lines.Add(notice);
        lines.AddRange(fields.Select(field => $"{field.Label}：{field.Value}"));
        if (detailHeading is not null && details is { Count: > 0 })
        {
            lines.Add("");
            lines.Add(detailHeading);
            lines.AddRange(details.Select(detail => "• " + detail));
        }

        var rows = string.Concat(fields.Select(field =>
            $"<tr><th scope=\"row\" align=\"left\" style=\"padding:10px 12px;border-bottom:1px solid #e5edf5;color:#475569;\">{Encode(field.Label)}</th>" +
            $"<td style=\"padding:10px 12px;border-bottom:1px solid #e5edf5;color:#172538;overflow-wrap:anywhere;\">{Encode(field.Value)}</td></tr>"));
        var warning = notice is null ? "" :
            $"<p style=\"padding:12px;background:#fff4dc;color:#71450a;\">{Encode(notice)}</p>";
        var detailHtml = detailHeading is not null && details is { Count: > 0 }
            ? $"<h2 style=\"font-size:17px;margin:24px 0 8px;\">{Encode(detailHeading)}</h2><ul style=\"padding-left:22px;\">" +
              string.Concat(details.Select(detail => $"<li style=\"margin:6px 0;overflow-wrap:anywhere;\">{Encode(detail)}</li>")) + "</ul>" : "";
        var button = "";
        if (Uri.TryCreate(link, UriKind.Absolute, out var uri) && uri.Scheme is "https" or "http")
        {
            lines.Add("");
            lines.Add("查看備份歷程：" + uri.AbsoluteUri);
            button = $"<p style=\"margin:24px 0 0;\"><a href=\"{Encode(uri.AbsoluteUri)}\" style=\"display:inline-block;background:#0f6cbd;color:#ffffff;padding:10px 16px;border-radius:6px;text-decoration:none;font-weight:bold;\">查看備份歷程</a></p>";
        }

        var html = $"""
            <!doctype html><html lang="zh-Hant"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1"></head>
            <body style="margin:0;background:#eef2f7;font-family:'Segoe UI','Microsoft JhengHei',sans-serif;font-size:15px;line-height:1.55;color:#172538;">
              <table role="presentation" width="100%" cellspacing="0" cellpadding="16" bgcolor="#eef2f7"><tr><td align="center">
                <table role="presentation" width="100%" cellspacing="0" cellpadding="0" bgcolor="#ffffff" style="max-width:640px;border:1px solid #d7e2ee;">
                  <tr><td bgcolor="#103b65" style="padding:22px 24px;color:#ffffff;">
                    <p style="margin:0 0 4px;color:#d0e7ff;font-size:13px;">Azure DevOps 備份管理</p>
                    <h1 style="margin:0;font-size:23px;line-height:1.35;">{Encode(title)}</h1>
                  </td></tr>
                  <tr><td style="padding:20px 24px 24px;">{warning}
                    <table width="100%" cellspacing="0" cellpadding="0">{rows}</table>{detailHtml}{button}
                  </td></tr>
                </table>
              </td></tr></table>
            </body></html>
            """;
        return new(string.Join('\n', lines), html);
    }

    public static string Size(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB", "PB", "EB"];
        decimal value = bytes;
        var unit = 0;
        while (value >= 1000 && unit < units.Length - 1)
        {
            value /= 1000;
            unit++;
        }
        return value.ToString(unit == 0 ? "0" : "0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    public static string Duration(long seconds)
    {
        var parts = new List<string>(3);
        if (seconds >= 3600) parts.Add($"{seconds / 3600} 小時");
        if (seconds / 60 % 60 > 0) parts.Add($"{seconds / 60 % 60} 分");
        if (seconds % 60 != 0 || parts.Count == 0) parts.Add($"{seconds % 60} 秒");
        return string.Join(' ', parts);
    }
}
