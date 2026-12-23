using Azure;
using Azure.Data.Tables;
using Azure.Storage;
using Azure.Storage.Blobs;
using Azure.Storage.Queues;
using AzureDevOpsBackup.Options;
using Microsoft.Extensions.Options;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AzureDevOpsBackup.Services.Storage;

public sealed class BackupStorage
{
    public static readonly string[] Tables =
    [
        "Organizations", "Projects", "Repositories", "BackupSchedules", "BackupJobs",
        "BackupHistories", "SystemSettings", "NotificationSettings", "AuditLogs"
    ];

    private readonly TableServiceClient tables;
    public BlobContainerClient Backups { get; }
    public BlobContainerClient Control { get; }
    public QueueClient Jobs { get; }

    public BackupStorage(IOptions<StorageOptions> options)
    {
        var storage = options.Value;
        var account = storage.AccountName;
        var tableOptions = new TableClientOptions();
        var blobOptions = new BlobClientOptions();
        var queueOptions = new QueueClientOptions { MessageEncoding = QueueMessageEncoding.Base64 };
        tableOptions.Retry.MaxRetries = blobOptions.Retry.MaxRetries = queueOptions.Retry.MaxRetries = 0;
        var credential = new StorageSharedKeyCredential(account, storage.AccountKey);
        tables = new(new Uri($"https://{account}.table.core.windows.net"), new TableSharedKeyCredential(account, storage.AccountKey), tableOptions);
        Backups = new(new Uri($"https://{account}.blob.core.windows.net/backups"), credential, blobOptions);
        Control = new(new Uri($"https://{account}.blob.core.windows.net/control"), credential, blobOptions);
        Jobs = new(new Uri($"https://{account}.queue.core.windows.net/backup-jobs"), credential, queueOptions);
    }

    internal BackupStorage(TableServiceClient tables, BlobContainerClient backups, BlobContainerClient control, QueueClient jobs)
    {
        this.tables = tables;
        Backups = backups;
        Control = control;
        Jobs = jobs;
    }

    public TableClient this[string table] => tables.GetTableClient(table);

    public async Task<TableEntity?> ReadAsync(string table, string partition, string key, CancellationToken ct)
    {
        var response = await this[table].GetEntityIfExistsAsync<TableEntity>(partition, key, cancellationToken: ct);
        return response.HasValue ? response.Value : null;
    }

    public AsyncPageable<TableEntity> Query(string table, FormattableString filter, CancellationToken ct) =>
        this[table].QueryAsync<TableEntity>(TableClient.CreateQueryFilter(filter), cancellationToken: ct);

    public static TableEntity Row(string partition, string key, DateTimeOffset now) =>
        new(partition, key) { ["SchemaVersion"] = 1, ["UpdatedUtc"] = now };

    public static string Key(params string[] ids)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(string.Join('\0', ids)));
        return Convert.ToHexStringLower(bytes.AsSpan(0, 16));
    }

    public static string Month(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyyMM", CultureInfo.InvariantCulture);

    public static string ReverseTime(DateTimeOffset time) =>
        (DateTime.MaxValue.Ticks - time.UtcTicks).ToString("D19", CultureInfo.InvariantCulture);

    public async Task AuditAsync(DateTimeOffset now, string action, string resource, string result,
        string correlationId, CancellationToken ct, string user = "System", string? ip = null,
        string? detail = null, string category = "Audit")
    {
        var row = Row(category + "_" + Month(now), ReverseTime(now) + "_" + Guid.NewGuid().ToString("N"), now);
        row["EventUtc"] = now;
        row["UserId"] = user;
        row["UserName"] = user;
        row["IPAddress"] = ip;
        row["Action"] = action;
        row["Resource"] = resource;
        row["Result"] = result;
        row["CorrelationId"] = correlationId;
        row["Detail"] = detail;
        await this["AuditLogs"].AddEntityAsync(row, ct);
    }
}


