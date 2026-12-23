using AzureDevOpsBackup.Services.Backup;
using AzureDevOpsBackup.Services.Notification;

namespace AzureDevOpsBackup.BackgroundServices;

public sealed class ScheduleLoop(IServiceScopeFactory factory, TimeProvider clock, ILogger<ScheduleLoop> logger)
    : ScopedLoop(factory, clock, logger, TimeSpan.FromMinutes(1))
{
    protected override Task TickAsync(IServiceProvider scope, CancellationToken ct) =>
        scope.GetRequiredService<Scheduling>().TickAsync(ct);
}

public sealed class MaintenanceLoop(IServiceScopeFactory factory, TimeProvider clock, ILogger<MaintenanceLoop> logger)
    : ScopedLoop(factory, clock, logger, TimeSpan.FromSeconds(15))
{
    protected override Task TickAsync(IServiceProvider scope, CancellationToken ct) =>
        scope.GetRequiredService<Maintenance>().TickAsync(ct);
}

public sealed class MailLoop(IServiceScopeFactory factory, TimeProvider clock, ILogger<MailLoop> logger)
    : ScopedLoop(factory, clock, logger, TimeSpan.FromSeconds(10))
{
    protected override Task TickAsync(IServiceProvider scope, CancellationToken ct) =>
        scope.GetRequiredService<Notifications>().TickAsync(ct);
}

