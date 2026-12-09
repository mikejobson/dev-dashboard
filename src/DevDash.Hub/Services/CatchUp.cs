using DevDash.Contracts;
using DevDash.Hub.Data;

namespace DevDash.Hub.Services;

/// <summary>One repo a "bring up to date" would fast-forward: the same pull its own Pull button queues.</summary>
public sealed record CatchUpItem(string RepoKey, string Name, string WorkingTree, SyncOffer Offer)
{
    public AgentAction Action => Offer.Action;

    public string Branch => Offer.Branch;
}

/// <summary>A repo on the machine whose checked-out branch is behind but is left out, and why.</summary>
public sealed record CatchUpSkip(string RepoKey, string Name, string Branch, string Reason);

/// <summary>What "bring this machine up to date" would do on one machine, and what it leaves alone.</summary>
/// <param name="Offline">Set when the machine is offline: nothing is offered from data that old.</param>
public sealed record CatchUpPlan(IReadOnlyList<CatchUpItem> Items, IReadOnlyList<CatchUpSkip> Skipped, string? Offline = null)
{
    public static readonly CatchUpPlan Empty = new([], []);

    public bool IsEmpty => Items.Count == 0 && Skipped.Count == 0;
}

/// <summary>
/// Works out "bring this machine up to date" (PLAN §31): every repo on a machine whose checked-out branch
/// is behind its upstream and can be fast-forwarded. Pure. The offers are <see cref="SyncOffers"/>' own, so
/// a repo is in the list exactly when its Pull button would be enabled; on top of that, nothing whose
/// state is old (an offline machine, a scan that could not read it) and nothing mid-merge or diverged.
/// </summary>
public static class CatchUp
{
    public static CatchUpPlan Plan(MachineView machine, IEnumerable<RepoRow> rows, bool online, DateTimeOffset now)
    {
        if (!online)
        {
            return new CatchUpPlan([], [], $"{machine.Machine.Hostname} is offline (seen {Fmt.Ago(machine.LastSeenAt, now)}), so nothing is offered from its last report.");
        }

        var items = new List<CatchUpItem>();
        var skipped = new List<CatchUpSkip>();
        foreach (var row in rows.Where(r => r.Kind == EntryKind.GitRepo))
        {
            var mine = row.Clones.Where(c => string.Equals(c.Machine.MachineId, machine.MachineId, StringComparison.OrdinalIgnoreCase)).ToList();
            if (mine.Count == 0)
            {
                continue;
            }

            var pulls = SyncOffers.For(mine).Where(o => o.Kind == SyncKind.Pull).ToList();
            foreach (var clone in mine)
            {
                if (clone.Git is not { Branch: { } branch, Detached: false, Behind: > 0 } git)
                {
                    continue;
                }

                var name = clone.IsLinkedWorktree || mine.Count(c => !c.IsLinkedWorktree) > 1 ? $"{row.Name} ({clone.DisplayName})" : row.Name;
                var offer = pulls.FirstOrDefault(o => o.Branch == branch && SameRepository(mine, o, clone));
                var through = offer is null ? null : mine.FirstOrDefault(c => DevDash.Core.RepoIdentity.SamePath(c.Entry.Path, offer.RepoPath));
                var reason = Reason(clone, git, offer, through, now);
                if (reason is not null)
                {
                    skipped.Add(new CatchUpSkip(row.Key, name, branch, reason));
                }
                else if (!items.Any(i => i.Offer.RepoPath == offer!.RepoPath && i.Branch == branch))
                {
                    items.Add(new CatchUpItem(row.Key, name, clone.Entry.Path, offer!));
                }
            }
        }

        return new CatchUpPlan(
            items.OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList(),
            skipped.OrderBy(s => s.Name, StringComparer.OrdinalIgnoreCase).ToList());
    }

    /// <summary>Why a working tree whose branch is behind is left out, or null when its pull is offered.</summary>
    private static string? Reason(CloneView clone, GitState git, SyncOffer? offer, CloneView? through, DateTimeOffset now)
    {
        if (clone.Entry.StaleSince is not null || through?.Entry.StaleSince is not null)
        {
            return "Its last scan could not read it, so what is shown is old.";
        }

        if (clone.Entry.Error is { } error)
        {
            return $"It could not be read: {error}";
        }

        if (GitBusy.Blocker(git, clone.Machine.Snapshot.ScannedAt, now) is { } busy)
        {
            return busy;
        }

        if (git.Conflicted > 0)
        {
            return $"It has {Fmt.Count(git.Conflicted, "conflicted file")}.";
        }

        if (git.Ahead > 0)
        {
            return $"{git.Branch} has diverged from {git.Upstream}: {git.Ahead} ahead and {git.Behind} behind. That needs a merge or a rebase, by hand.";
        }

        if (git.UpstreamGone || git.Upstream is null)
        {
            return $"{git.Branch} has no upstream to pull from.";
        }

        if (git.IsDirty)
        {
            return $"It has {Fmt.Count(git.DirtyCount, "uncommitted change")}. Commit or stash them first.";
        }

        if (offer is null)
        {
            return $"{git.Branch} tracks {git.Upstream}, not a branch of the same name, so the dashboard does not pull it.";
        }

        return offer.Blocked;
    }

    /// <summary>True when the offer is for the repository the working tree belongs to (its shared .git folder).</summary>
    private static bool SameRepository(List<CloneView> mine, SyncOffer offer, CloneView clone)
    {
        var through = mine.FirstOrDefault(c => DevDash.Core.RepoIdentity.SamePath(c.Entry.Path, offer.RepoPath));
        return through is not null && (through.Git?.CommonDir ?? through.Entry.Path) == (clone.Git?.CommonDir ?? clone.Entry.Path);
    }
}

/// <summary>One "bring up to date" the user confirmed: the pulls it queued, and what queueing each said.</summary>
public sealed class CatchUpBatch(string machineId, DateTimeOffset startedAt)
{
    public string MachineId { get; } = machineId;

    public DateTimeOffset StartedAt { get; } = startedAt;

    public List<(CatchUpItem Item, string? Refused)> Items { get; } = [];
}

/// <summary>Where one repo of a batch has got to, in words.</summary>
public sealed record CatchUpProgress(CatchUpItem Item, string Text, string Class, string? Detail, bool Pending, bool Finished);

/// <summary>
/// The "bring up to date" runs of one browser tab: one batch per machine. A batch is a list of the same
/// single pulls the per-repo buttons queue, each through <see cref="ActionBoard.QueueAsync"/> and so each
/// validated by <see cref="ActionQueue"/> as if it were clicked alone; this only remembers which they were.
/// Since 0.8.4 an agent takes one action per claim, so they run one after another; <see cref="Progress"/>
/// says which is running and how many wait.
/// </summary>
public sealed class CatchUpBoard(ActionBoard actions, TimeProvider time)
{
    private readonly Dictionary<string, CatchUpBatch> _batches = new(StringComparer.OrdinalIgnoreCase);

    public CatchUpBatch? For(string machineId) => _batches.GetValueOrDefault(machineId);

    /// <summary>Queues each item in turn and records what each queueing said. Returns the batch.</summary>
    public async Task<CatchUpBatch> QueueAsync(MachineView machine, IReadOnlyList<CatchUpItem> items)
    {
        var batch = new CatchUpBatch(machine.MachineId, time.GetUtcNow());
        _batches[machine.MachineId] = batch;
        foreach (var item in items)
        {
            batch.Items.Add((item, await actions.QueueAsync(machine.MachineId, item.Action)));
        }

        return batch;
    }

    public void Forget(string machineId) => _batches.Remove(machineId);

    /// <summary>Each repo's state, in queue order: refused, waiting (with its place), running, done or failed.</summary>
    public IReadOnlyList<CatchUpProgress> Progress(CatchUpBatch batch)
    {
        var statuses = batch.Items.Select(i => (i.Item, i.Refused, Status: i.Refused is null ? actions.StatusOf(batch.MachineId, i.Item.Action) : ActionStatus.None)).ToList();
        var waiting = statuses.Where(s => s.Status.Row is { Status: AgentActionStatus.Queued }).OrderBy(s => s.Status.Row!.Id).Select(s => s.Item).ToList();
        var running = statuses.Any(s => s.Status.Row is { Status: AgentActionStatus.Claimed });
        return statuses.Select(s =>
        {
            if (s.Refused is { } refused)
            {
                return new CatchUpProgress(s.Item, "not queued", "danger", refused, false, true);
            }

            var row = s.Status.Row;
            return row?.Status switch
            {
                AgentActionStatus.Queued => new CatchUpProgress(s.Item, Waiting(waiting.IndexOf(s.Item), running), "muted", null, true, false),
                AgentActionStatus.Claimed => new CatchUpProgress(s.Item, "running now", "info", null, true, false),
                AgentActionStatus.Succeeded => new CatchUpProgress(s.Item, "done", "ok", row.Output, false, true),
                AgentActionStatus.Failed => new CatchUpProgress(s.Item, "failed", "danger", string.IsNullOrWhiteSpace(row.Output) ? "The agent reported a failure." : row.Output, false, true),
                AgentActionStatus.Expired => new CatchUpProgress(s.Item, "expired, not run", "muted", row.Output, false, true),
                // Finished long enough ago that the hub no longer shows it beside buttons.
                _ => new CatchUpProgress(s.Item, "finished", "muted", null, false, true),
            };
        }).ToList();

        static string Waiting(int place, bool running) => (place, running) switch
        {
            (0, false) => "next",
            (0, true) => "waiting, next in line",
            _ => $"waiting, {Ordinal(place + 1)} in line",
        };
    }

    /// <summary>"2 of 5 done, 1 running, 2 waiting", and failures when there are any.</summary>
    public static string Summary(IReadOnlyList<CatchUpProgress> progress)
    {
        var done = progress.Count(p => p.Class == "ok");
        var failed = progress.Count(p => p.Finished && p.Class == "danger");
        var running = progress.Count(p => p.Text == "running now");
        var waiting = progress.Count(p => p.Pending) - running;
        var parts = new List<string> { $"{done} of {progress.Count} done" };
        if (running > 0) { parts.Add($"{running} running"); }
        if (waiting > 0) { parts.Add($"{waiting} waiting"); }
        if (failed > 0) { parts.Add($"{failed} failed"); }
        return string.Join(", ", parts);
    }

    /// <summary>For the header button, where there is little room: "Updating 1/3", "Updated 3/3", "Updated 2/3, 1 failed".</summary>
    public static string Short(IReadOnlyList<CatchUpProgress> progress)
    {
        var done = progress.Count(p => p.Class == "ok");
        var failed = progress.Count(p => p.Finished && p.Class == "danger");
        var text = $"{(progress.Any(p => p.Pending) ? "Updating" : "Updated")} {done}/{progress.Count}";
        return failed > 0 ? $"{text}, {failed} failed" : text;
    }

    private static string Ordinal(int n) => (n % 100) switch
    {
        11 or 12 or 13 => $"{n}th",
        _ => (n % 10) switch { 1 => $"{n}st", 2 => $"{n}nd", 3 => $"{n}rd", _ => $"{n}th" },
    };
}
