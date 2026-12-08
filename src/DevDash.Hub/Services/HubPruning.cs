using DevDash.Contracts;
using DevDash.Core;
using DevDash.Hub.Data;
using DevDash.Hub.GitHub;
using Microsoft.EntityFrameworkCore;

namespace DevDash.Hub.Services;

/// <summary>What one pruning pass removed.</summary>
public sealed record PruneResult(int FindingStates, int IssueThreads, int Tombstones)
{
    public int Total => FindingStates + IssueThreads + Tombstones;
}

/// <summary>
/// Keeps the small tables small, once a day (from <see cref="Backup.MaintenanceWorker"/>). Only rows that no longer
/// change what any page shows or any rule decides are removed:
/// <list type="bullet">
/// <item><c>FindingStates</c>: snoozes that ran out more than <see cref="KeepFinished"/> ago (an expired snooze is
/// already the same as no decision), and dismissals older than <see cref="KeepDismissed"/> of findings that no longer
/// exist;</item>
/// <item><c>IssueThreads</c>: rows for issues that are no longer open (in a repo whose issues were read without an
/// error), untouched for <see cref="KeepIssueRows"/>; a row that started a thread is kept for
/// <see cref="KeepStartedIssueRows"/>, so a quickly reopened issue is not started again;</item>
/// <item><c>RemovedProjects</c>: tombstones the Removed projects list already hides (the folder is back on its
/// machine), and unconfirmed ones whose removal finished more than <see cref="KeepFinished"/> ago without a result.</item>
/// </list>
/// </summary>
public sealed class HubPruning(
    IDbContextFactory<DevDashDbContext> dbFactory,
    SnapshotStore snapshots,
    FindingsService findings,
    IssueStore issues,
    TimeProvider time,
    ILogger<HubPruning> logger)
{
    public static readonly TimeSpan KeepFinished = TimeSpan.FromDays(7);
    public static readonly TimeSpan KeepDismissed = TimeSpan.FromDays(90);
    public static readonly TimeSpan KeepIssueRows = TimeSpan.FromDays(30);
    public static readonly TimeSpan KeepStartedIssueRows = TimeSpan.FromDays(180);

    public async Task<PruneResult> PruneAsync(CancellationToken ct = default)
    {
        var now = time.GetUtcNow();
        await using var db = await dbFactory.CreateDbContextAsync(ct);

        // Findings: one evaluation says which still exist.
        var current = (await findings.GetAsync(ct)).Select(v => v.Finding.Fingerprint).ToHashSet(StringComparer.Ordinal);
        var states = await db.FindingStates.AsNoTracking().Select(s => new { s.Fingerprint, s.Status, s.SnoozedUntil, s.UpdatedAt }).ToListAsync(ct);
        var staleStates = states
            .Where(s => s.Status == FindingStatus.Snoozed
                ? s.SnoozedUntil is not { } until || now - until > KeepFinished
                : !current.Contains(s.Fingerprint) && now - s.UpdatedAt > KeepDismissed)
            .Select(s => s.Fingerprint)
            .ToList();
        var findingRows = staleStates.Count == 0 ? 0 : await db.FindingStates.Where(s => staleStates.Contains(s.Fingerprint)).ExecuteDeleteAsync(ct);

        // Issue rows: only judged against repos whose open issues were read cleanly.
        var issueSnapshot = await issues.GetAsync(ct);
        var issueRows = 0;
        if (issueSnapshot.PolledAt is not null)
        {
            var read = issueSnapshot.Repos.Values.Where(r => r.Error is null).Select(r => r.RepoKey).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var open = issueSnapshot.All.Select(i => (i.RepoKey.ToLowerInvariant(), i.Number)).ToHashSet();
            var rows = await db.IssueThreads.AsNoTracking().Select(t => new { t.Id, t.Repo, t.Number, t.ActionId, t.UpdatedAt }).ToListAsync(ct);
            var closed = rows
                .Where(r => read.Contains(r.Repo) && !open.Contains((r.Repo.ToLowerInvariant(), r.Number)))
                .Where(r => now - r.UpdatedAt > (r.ActionId is null ? KeepIssueRows : KeepStartedIssueRows))
                .Select(r => r.Id)
                .ToList();
            issueRows = closed.Count == 0 ? 0 : await db.IssueThreads.Where(t => closed.Contains(t.Id)).ExecuteDeleteAsync(ct);
        }

        // Tombstones.
        var tombstones = await db.RemovedProjects.AsNoTracking().ToListAsync(ct);
        var actionIds = tombstones.Where(t => t.RemovedAt is null).Select(t => t.ActionId).ToList();
        var finished = (await db.AgentActions.AsNoTracking()
                .Where(a => actionIds.Contains(a.Id))
                .Select(a => new { a.Id, a.Status, a.CompletedAt })
                .ToListAsync(ct))
            .ToDictionary(a => a.Id);
        var gone = tombstones
            .Where(t => t.RemovedAt is null
                ? !finished.TryGetValue(t.ActionId, out var action)
                    ? now - t.QueuedAt > KeepFinished // its action was trimmed from the audit trail
                    : action.Status is not (AgentActionStatus.Queued or AgentActionStatus.Claimed) && action.CompletedAt is { } done && now - done > KeepFinished
                : !t.IsArchived && snapshots.Get(t.MachineId) is { } machine && RepoIdentity.Flatten(machine.Snapshot.Entries).Any(e => e.Path == t.Path))
            .Select(t => t.Id)
            .ToList();
        var tombstoneRows = gone.Count == 0 ? 0 : await db.RemovedProjects.Where(r => gone.Contains(r.Id)).ExecuteDeleteAsync(ct);

        var result = new PruneResult(findingRows, issueRows, tombstoneRows);
        if (result.Total > 0)
        {
            logger.LogInformation("Pruned {FindingStates} finding decisions, {IssueThreads} issue rows and {Tombstones} removed-project rows that no longer matter",
                result.FindingStates, result.IssueThreads, result.Tombstones);
        }

        return result;
    }
}
