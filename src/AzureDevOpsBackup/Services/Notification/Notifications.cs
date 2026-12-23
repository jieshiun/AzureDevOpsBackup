using Azure;
using Azure.Data.Tables;
using AzureDevOpsBackup.Options;
using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Storage;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Text.Json;

namespace AzureDevOpsBackup.Services.Notification;

public sealed record MailConfiguration(string[] To, string[] Cc, string[] Bcc,
    string SummaryMode = "Daily", string SummaryTime = "08:00", int GroupMinutes = 15);

public sealed class Notifications(BackupStorage storage, JobStore jobs, IMailSender mail, LeaseManager leases,
    IOptions<AppOptions> app, TimeProvider clock)
{
    private const string Table = "NotificationSettings";
    private string Platform => app.Value.PublicBaseUrl.TrimEnd('/');
    public static bool Failure(string? state) => state is "Failed" or "Timeout" or "Interrupted";

    public static string SuccessRate(int completed, int failed) =>
        completed + failed == 0 ? "無資料" : ((double)completed / (completed + failed)).ToString("P1", CultureInfo.InvariantCulture);

    public async Task<MailConfiguration> ConfigurationAsync(CancellationToken ct)
    {
        var row = await storage.ReadAsync(Table, "SETTINGS", "Mail", ct);
        string[] Read(string column) => JsonSerializer.Deserialize<string[]>(row?.GetString(column) ?? "[]") ?? [];
        return new(Read("ToJson"), Read("CcJson"), Read("BccJson"), row?.GetString("SummaryMode") ?? "Daily",
            row?.GetString("SummaryTime") ?? "08:00", row?.GetInt32("GroupMinutes") ?? 15);
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await using var lease = await leases.TryAcquireAsync("notifications", ct);
        if (lease is null)
            return;
        var token = lease.Token;
        var configuration = await ConfigurationAsync(token);
        if (configuration.To.Length == 0)
            return;
        var recipients = MailRecipients.Validate(configuration.To, configuration.Cc, configuration.Bcc);
        var now = clock.GetUtcNow();
        await foreach (var ambiguous in storage.Query(Table, $"State eq {"Sending"}", token))
        {
            ambiguous["State"] = "Unknown";
            ambiguous["UpdatedUtc"] = now;
            await storage[Table].UpdateEntityAsync(ambiguous, ambiguous.ETag, TableUpdateMode.Replace, token);
        }

        var pending = new List<(TableEntity Event, TableEntity Job)>();
        await foreach (var evt in storage.Query(JobStore.Jobs, $"Notify eq {true}", token))
            if (await jobs.ReadAsync(evt.PartitionKey, evt.GetString("JobId")!, token) is { } job && Failure(job.GetString("Status")))
                pending.Add((evt, job));

        foreach (var (evt, job) in pending.OrderBy(item => item.Job.GetDateTimeOffset("EndedUtc")))
            await RegisterFailureAsync(evt, job, configuration.GroupMinutes, recipients, token);

        await foreach (var group in storage.Query(Table, $"Kind eq {"Group"} and State eq {"Open"} and WindowEndUtc le {now}", token))
            await CloseGroupAsync(group, recipients, token);

        if (configuration.SummaryMode != "Off")
            await SummaryAsync(configuration, recipients, now, token);
    }

    private async Task RegisterFailureAsync(TableEntity evt, TableEntity job, int groupMinutes, MailRecipients recipients, CancellationToken ct)
    {
        var id = JobStore.Id(job);
        var target = JobStore.Target(job);
        var groupKey = BackupStorage.Key(target.OrgKey, job.GetString("Status")!, job.GetString("Phase")!,
            job.GetString("ErrorCode") ?? "");
        var ended = job.GetDateTimeOffset("EndedUtc")!.Value;
        var jobPartition = EventPartition(ended);
        var member = await storage.ReadAsync(Table, jobPartition, "FAIL_" + id, ct);
        if (member is null)
        {
            TableEntity? group = null;
            await foreach (var candidate in storage.Query(Table,
                $"Kind eq {"Group"} and GroupKey eq {groupKey} and WindowStartUtc le {ended} and WindowEndUtc gt {ended}", ct))
            {
                group = candidate;
                break;
            }
            if (group is null)
            {
                group = Event(ended, "GROUP_" + id, "Group", "Open");
                group["GroupKey"] = groupKey;
                group["WindowEndUtc"] = ended.AddMinutes(groupMinutes);
                group["ErrorCode"] = job.GetString("ErrorCode");
                group["FirstJob"] = id;
                await storage[Table].AddEntityAsync(group, ct);
            }
            var first = group.GetString("FirstJob") == id;
            member = Event(ended, "FAIL_" + id, "Failure", first ? "Pending" : "Grouped");
            member["GroupKey"] = group.RowKey;
            member["JobId"] = id;
            member["RepoName"] = target.Repository;
            member["WindowEndUtc"] = group.GetDateTimeOffset("WindowEndUtc");
            await storage[Table].AddEntityAsync(member, ct);
            member = await storage.ReadAsync(Table, member.PartitionKey, member.RowKey, ct) ?? throw new InvalidOperationException();
        }
        if (member.GetString("State") == "Pending")
        {
            var status = Label(job.GetString("Status"));
            var body = BackupMail.Create($"備份{status}",
                [("備份來源", $"{target.Organization} / {target.Project} / {target.Repository}"),
                 ("結束時間（台灣）", TaipeiText(ended)), ("執行階段", Label(job.GetString("Phase"))),
                 ("原因", Label(job.GetString("ErrorCode")))],
                $"{Platform}/?page=history");
            await SendEventAsync(member, recipients,
                $"[AzureDevOpsBackup] 備份{status}｜{target.Project}/{target.Repository}", body, ct);
        }
        evt["Notify"] = false;
        evt["UpdatedUtc"] = clock.GetUtcNow();
        await storage[JobStore.Jobs].UpdateEntityAsync(evt, evt.ETag, TableUpdateMode.Replace, ct);
    }

    private async Task CloseGroupAsync(TableEntity group, MailRecipients recipients, CancellationToken ct)
    {
        var rows = new List<string>();
        await foreach (var member in storage.Query(Table, $"Kind eq {"Failure"} and GroupKey eq {group.RowKey}", ct))
        {
            if (member.GetString("JobId") != group.GetString("FirstJob"))
                rows.Add(member.GetString("RepoName") ?? "");
        }
        if (rows.Count == 0)
        {
            group["State"] = "NoAdditionalFailures";
            await storage[Table].UpdateEntityAsync(group, group.ETag, TableUpdateMode.Replace, ct);
            return;
        }
        group["Count"] = rows.Count;
        var body = BackupMail.Create("同類失敗彙整",
            [("統計期間（台灣）", $"{TaipeiText(group.GetDateTimeOffset("WindowStartUtc")!.Value)} 至 {TaipeiText(group.GetDateTimeOffset("WindowEndUtc")!.Value)}"),
             ("新增失敗", $"{rows.Count:N0} 筆"), ("同類失敗總數", $"{rows.Count + 1:N0} 筆"),
             ("原因", Label(group.GetString("ErrorCode")))],
            $"{Platform}/?page=history", detailHeading: "受影響的儲存庫", details: rows.Distinct().ToArray());
        await SendEventAsync(group, recipients, $"[AzureDevOpsBackup] 同類失敗彙整｜新增 {rows.Count} 筆", body, ct);
    }

    public static (DateTimeOffset From, DateTimeOffset Until) SummaryWindow(DateTimeOffset now, string at, DateTimeOffset? previous)
    {
        var local = TimeZoneInfo.ConvertTime(now, JobStore.Taipei);
        var time = TimeOnly.ParseExact(at, "HH:mm", CultureInfo.InvariantCulture);
        var localDate = DateOnly.FromDateTime(local.DateTime);
        if (TimeOnly.FromDateTime(local.DateTime) < time)
            localDate = localDate.AddDays(-1);
        var until = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(localDate.ToDateTime(time), JobStore.Taipei));
        return (previous is { } from && from < until ? from : until.AddDays(-1), until);
    }

    private async Task SummaryAsync(MailConfiguration configuration, MailRecipients recipients, DateTimeOffset now, CancellationToken ct)
    {
        var configRow = await storage.ReadAsync(Table, "SETTINGS", "Mail", ct);
        var previous = configRow?.GetDateTimeOffset("LastCutoffUtc");
        var (from, until) = SummaryWindow(now, configuration.SummaryTime, previous);
        if (previous >= until)
            return;
        var key = "SUMMARY_" + TimeZoneInfo.ConvertTime(until, JobStore.Taipei).ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var summary = await storage.ReadAsync(Table, EventPartition(until), key, ct);
        if (summary is null)
        {
            summary = Event(until, key, "Summary", "Pending");
            summary["WindowStartUtc"] = from;
            await storage[Table].AddEntityAsync(summary, ct);
            summary = await storage.ReadAsync(Table, summary.PartitionKey, key, ct) ?? throw new InvalidOperationException();
        }
        if (summary.GetString("State") == "Pending")
        {
            var counts = new Dictionary<string, int>(StringComparer.Ordinal)
            {
                ["Completed"] = 0, ["Failed"] = 0, ["Timeout"] = 0, ["Interrupted"] = 0, ["Cancelled"] = 0, ["Skipped"] = 0
            };
            var failures = new List<string>();
            var missing = false;
            long duration = 0;
            long bytes = 0;
            await foreach (var row in storage.Query(JobStore.Jobs, $"EndedUtc ge {from} and EndedUtc lt {until}", ct))
            {
                var status = row.GetString("Status")!;
                counts[status]++;
                var ended = row.GetDateTimeOffset("EndedUtc")!.Value;
                if (row.GetDateTimeOffset("StartedUtc") is { } started)
                    duration += (long)(ended - started).TotalSeconds;
                var evt = await storage.ReadAsync(JobStore.Jobs, row.PartitionKey, "OUT_" + JobStore.Id(row), ct);
                var history = await storage.ReadAsync(JobStore.Histories, BackupStorage.Month(ended),
                    "H_" + BackupStorage.ReverseTime(ended) + "_" + JobStore.Id(row), ct);
                missing |= evt?.GetString("State") != "Projected" || history is null;
                if (status == "Completed" && evt?.GetString("PairJson") is { } json &&
                    JsonSerializer.Deserialize<PublishedPair>(json, JobStore.Json) is { } pair)
                    bytes += pair.BundleBytes + pair.ZipBytes;
                if (Failure(status))
                {
                    var target = JobStore.Target(row);
                    var reason = row.GetString("ErrorCode");
                    failures.Add($"{target.Project} / {target.Repository} · {Label(status)}" +
                        (string.IsNullOrEmpty(reason) || reason == status ? "" : $"（{Label(reason)}）"));
                }
            }

            summary["Count"] = counts.Values.Sum();
            var failed = counts["Failed"] + counts["Interrupted"] + counts["Timeout"];
            if (configuration.SummaryMode == "Daily" || failed > 0)
            {
                var calendar = TimeZoneInfo.ConvertTime(until, JobStore.Taipei).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                var body = BackupMail.Create("每日備份報告 · " + calendar,
                    [("統計期間（台灣）", $"{TaipeiText(from)} 至 {TaipeiText(until)}"),
                     ("成功率", SuccessRate(counts["Completed"], failed)), ("新增備份容量", BackupMail.Size(bytes)),
                     ("累計耗時", BackupMail.Duration(duration)),
                     .. counts.Select(item => (Label(item.Key), $"{item.Value:N0} 筆"))],
                    $"{Platform}/?page=history", missing ? "資料不完整，部分備份歷程尚未寫入。" : null,
                    "失敗、逾時與中斷明細", failures);
                await SendEventAsync(summary, recipients, "[AzureDevOpsBackup] 每日備份報告 - " + calendar, body, ct);
            }
            else
            {
                summary["State"] = "Suppressed";
                await storage[Table].UpdateEntityAsync(summary, summary.ETag, TableUpdateMode.Replace, ct);
            }
        }
        if (configRow is not null)
        {
            configRow["LastCutoffUtc"] = until;
            configRow["UpdatedUtc"] = now;
            await storage[Table].UpdateEntityAsync(configRow, configRow.ETag, TableUpdateMode.Replace, ct);
        }
    }

    private static string Label(string? value) => value switch
    {
        "Completed" => "成功", "Failed" => "失敗", "Timeout" => "逾時", "Interrupted" => "中斷",
        "Cancelled" => "已取消", "Skipped" => "略過", "Init" => "初始化", "Auth" => "驗證身分",
        "Clone" => "鏡像複製", "Bundle" => "產製 Bundle", "Zip" => "產製 ZIP", "Upload" => "上傳",
        "Commit" => "發布", "Cleanup" => "清理", "EmptyRepository" => "儲存庫沒有可備份的內容",
        null or "" => "—", _ => value
    };

    private async Task SendEventAsync(TableEntity evt, MailRecipients recipients, string subject, BackupMail body, CancellationToken ct)
    {
        evt["State"] = "Sending";
        evt["UpdatedUtc"] = clock.GetUtcNow();
        await storage[Table].UpdateEntityAsync(evt, evt.ETag, TableUpdateMode.Replace, ct);
        evt = await storage.ReadAsync(Table, evt.PartitionKey, evt.RowKey, ct) ?? throw new InvalidOperationException();
        var result = await mail.SendAsync(recipients, subject, body.Text, ct, body.Html);
        evt["State"] = result.State;
        evt["ProviderId"] = result.ProviderId;
        evt["SentUtc"] = evt["UpdatedUtc"] = clock.GetUtcNow();
        await storage[Table].UpdateEntityAsync(evt, evt.ETag, TableUpdateMode.Replace, ct);
        await storage.AuditAsync(clock.GetUtcNow(), "Mail", evt.GetString("Kind")!, result.State, evt.RowKey, ct, category: "Mail");
    }

    private TableEntity Event(DateTimeOffset when, string key, string kind, string state)
    {
        var evt = BackupStorage.Row(EventPartition(when), key, clock.GetUtcNow());
        evt["Kind"] = kind;
        evt["State"] = state;
        evt["Count"] = 1;
        evt["WindowStartUtc"] = evt["WindowEndUtc"] = when;
        return evt;
    }

    private static string EventPartition(DateTimeOffset date) => "EVENT_" + date.UtcDateTime.ToString("yyyyMMdd", CultureInfo.InvariantCulture);

    private static string TaipeiText(DateTimeOffset date) =>
        TimeZoneInfo.ConvertTime(date, JobStore.Taipei).ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture);
}



