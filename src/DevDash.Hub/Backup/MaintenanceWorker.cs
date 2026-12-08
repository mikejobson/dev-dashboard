using DevDash.Hub.History;
using DevDash.Hub.Services;

namespace DevDash.Hub.Backup;

/// <summary>
/// The hub's housekeeping, on its own timer so it runs whether or not agents are pushing. Every hour: a WAL
/// checkpoint. Once a day (the hub's local day): the history's pruning, the small tables' pruning
/// (<see cref="HubPruning"/>), and the daily backup, which is retried hourly while it fails.
/// </summary>
public sealed class MaintenanceWorker(
    BackupService backups,
    HistoryStore history,
    HubPruning pruning,
    TimeProvider time,
    ILogger<MaintenanceWorker> logger) : BackgroundService
{
    /// <summary>How long after start-up the first pass runs: the hub settles and agents report first.</summary>
    public TimeSpan StartDelay { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan Interval { get; init; } = TimeSpan.FromHours(1);

    private DateOnly _prunedOn;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(StartDelay, time, stoppingToken);
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunOnceAsync(stoppingToken);
                await Task.Delay(Interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // shutting down
        }
    }

    /// <summary>One pass. Each step stands alone: one failing does not stop the others, or the hub.</summary>
    public async Task RunOnceAsync(CancellationToken ct)
    {
        var now = time.GetUtcNow();
        var today = DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(now, time.LocalTimeZone).DateTime);
        if (_prunedOn != today)
        {
            await StepAsync("prune history", () => history.PruneAsync(ct), ct);
            await StepAsync("prune old rows", () => pruning.PruneAsync(ct), ct);
            _prunedOn = today;
        }

        if (backups.IsDue(now, time.LocalTimeZone))
        {
            await StepAsync("back up", () => backups.CreateAsync("daily", ct), ct);
        }

        await StepAsync("checkpoint the write-ahead log", () => backups.CheckpointAsync(ct), ct);
    }

    private async Task StepAsync(string what, Func<Task> step, CancellationToken ct)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Maintenance: could not {What}", what);
        }
    }
}
