using DevDash.Contracts;
using DevDash.Core;

namespace DevDash.Hub.Services;

/// <summary>One entry that the last scan could not read: kept from an earlier scan (stale), or never read.</summary>
public sealed record UnreadEntry(string Path, string Name, bool Stale, string? Reason, DateTimeOffset? Since);

/// <summary>A repository whose fetches are failing (one row per repository, not per worktree).</summary>
public sealed record FailingFetch(string Path, string Name, FetchHealth Fetch);

/// <summary>What the Agent health view and the MCP machine tool say about one machine's scans (§29).</summary>
public sealed record AgentHealthRow(
    MachineView Machine,
    ScanHealth? Health,
    IReadOnlyList<UnreadEntry> Unread,
    IReadOnlyList<FailingFetch> FailingFetches)
{
    /// <summary>True when the agent sends scan health (0.9.0 and later). An older one still shows what it can.</summary>
    public bool Reported => Health is not null;

    /// <summary>True when the newest full scan failed outright: the error is later than the scan the dashboard shows.</summary>
    public bool FailingNow => Health is { LastErrorAt: { } at } health && at > health.ScannedAt;

    /// <summary>Anything to look at: a failing scan, unread entries, failing fetches, or timeouts in the last scan.</summary>
    public bool NeedsAttention => FailingNow || Unread.Count > 0 || FailingFetches.Count > 0 || Health is { GitTimeouts: > 0 };
}

/// <summary>Pure: the agent health of each machine from its last snapshot.</summary>
public static class AgentHealthView
{
    /// <summary>The release whose agents send <see cref="ScanHealth"/>.</summary>
    public const string MinAgentVersion = "0.9.0";

    /// <summary>Most unread entries and failing fetches listed per machine; the counts say how many there are.</summary>
    public const int MaxListed = 20;

    public const string UpdateHint = "Update the agent to 0.9.0 or later to see what its scans cost and how its fetches are going.";

    public static IReadOnlyList<AgentHealthRow> For(IEnumerable<MachineView> machines) => machines.Select(Of).ToList();

    public static AgentHealthRow Of(MachineView machine)
    {
        var entries = RepoIdentity.Flatten(machine.Snapshot.Entries).ToList();
        var unread = entries
            .Where(e => e.StaleSince is not null || e.Error is not null)
            .Select(e => new UnreadEntry(e.Path, e.Name, e.StaleSince is not null, e.Error, e.StaleSince))
            .OrderBy(e => e.Path, StringComparer.Ordinal)
            .ToList();

        // Worktrees of one repository share its fetches: one row, on the main working tree when it is scanned.
        var failing = entries
            .Where(e => e.Git?.Fetch is { Failures: > 0 })
            .GroupBy(e => e.Git!.CommonDir ?? e.Path, StringComparer.Ordinal)
            .Select(g => g.OrderBy(e => e.Git!.IsLinkedWorktree).ThenBy(e => e.Path, StringComparer.Ordinal).First())
            .Select(e => new FailingFetch(e.Path, e.Name, e.Git!.Fetch!))
            .OrderBy(f => f.Path, StringComparer.Ordinal)
            .ToList();

        return new AgentHealthRow(machine, machine.Snapshot.Health, unread, failing);
    }

    /// <summary>What a fetch problem means, in words.</summary>
    public static string Describe(string? problem) => problem switch
    {
        FetchProblems.Authentication => "sign-in failed",
        FetchProblems.RemoteGone => "remote not found",
        FetchProblems.Offline => "could not reach the remote",
        FetchProblems.TimedOut => "timed out",
        FetchProblems.Refused => "not run: the repository's config could run a program",
        _ => "failed",
    };

    /// <summary>The same facts for the MCP machine tool: small, with paths, and the update hint for an older agent.</summary>
    public static object Json(AgentHealthRow row) => new
    {
        reported = row.Reported,
        note = row.Reported ? null : UpdateHint,
        lastFullScan = row.Health?.ScannedAt,
        durationMs = row.Health?.DurationMs,
        parallelism = row.Health?.Parallelism,
        gitCalls = row.Health?.GitCalls,
        gitTimeouts = row.Health?.GitTimeouts,
        retriedAlone = row.Health?.Retried,
        slowestEntries = row.Health?.SlowestEntries.Select(e => new { path = e.Path, ms = e.Ms, gitCalls = e.GitCalls, gitTimeouts = e.GitTimeouts }),
        costliestCommands = row.Health?.Commands.Select(c => new { name = c.Name, calls = c.Calls, totalMs = c.TotalMs, maxMs = c.MaxMs, timedOut = c.TimedOut }),
        lastScanError = row.Health?.LastError,
        lastScanErrorAt = row.Health?.LastErrorAt,
        failingNow = row.FailingNow,
        unreadEntryCount = row.Unread.Count,
        unreadEntries = row.Unread.Take(MaxListed).Select(u => new { path = u.Path, state = u.Stale ? "stale" : "unreadable", reason = u.Reason, since = u.Since }),
        failingFetchCount = row.FailingFetches.Count,
        failingFetches = row.FailingFetches.Take(MaxListed).Select(f => new
        {
            path = f.Path,
            problem = f.Fetch.Problem,
            error = f.Fetch.LastError,
            failures = f.Fetch.Failures,
            lastSuccess = f.Fetch.LastSuccessAt,
            nextAttempt = f.Fetch.NextAttemptAt,
        }),
    };
}
