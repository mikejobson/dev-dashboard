using DevDash.Contracts;
using DevDash.Core.Safety;

namespace DevDash.Hub.Services;

/// <summary>What is out of step between two or more machines' copies of one repo.</summary>
public enum DifferenceKind
{
    /// <summary>Different branches checked out (a detached HEAD counts as its own "branch").</summary>
    Branches,

    /// <summary>The same branch checked out at different commits.</summary>
    Commits,

    /// <summary>One copy's checked-out branch is behind its upstream while another copy's is not.</summary>
    Behind,
}

/// <summary>One way a repo differs across machines, in words.</summary>
/// <param name="InvolvesOldData">A copy in it is from an offline machine or a scan that could not read the repo, and the text says so.</param>
/// <param name="OnlyFromOldData">Without those old copies there would be no difference: it may already be gone.</param>
public sealed record CopyDifference(DifferenceKind Kind, string Text, bool InvolvesOldData, bool OnlyFromOldData);

/// <summary>How a repo is spread over the machines: on how many, and what differs between them.</summary>
public sealed record RepoSpread(IReadOnlyList<string> MachineIds, IReadOnlyList<CopyDifference> Differences)
{
    public static readonly RepoSpread None = new([], []);

    public bool Differs => Differences.Count > 0;

    /// <summary>Present on exactly one machine: worth knowing before that machine is wiped or lost.</summary>
    public bool OnlyOnOne => MachineIds.Count == 1;
}

/// <summary>A sentence about one machine's only copy: is everything in it on a remote?</summary>
public sealed record SingleCopyVerdict(string Text, string Class, string Title);

/// <summary>
/// The cross-machine view of the Local page (PLAN §31): which repos differ between machines, and which
/// are on one machine only. Pure: it reads the rows and the machines' freshness and nothing else.
/// </summary>
public static class CrossMachine
{
    /// <summary>A copy the comparison looks at: a main working tree, with what to say if its data is old.</summary>
    private sealed record Copy(CloneView View, string Label, string? Old)
    {
        public GitState Git => View.Git!;

        public string MachineId => View.Machine.MachineId;

        /// <summary>What is checked out: the branch, or the detached commit.</summary>
        public string Ref => Git.Branch is { } branch && !Git.Detached ? branch : $"detached at {Fmt.Sha(Git.HeadSha)}";

        public bool OnBranch => Git.Branch is not null && !Git.Detached;

        public bool Tracks => Git.Upstream is not null && !Git.UpstreamGone;

        /// <summary>The machine's name, with "(as of 3d ago, offline)" when the data is not current.</summary>
        public string Named => Old is null ? Label : $"{Label} ({Old})";
    }

    /// <summary>
    /// Works out the spread of one row. <paramref name="isOnline"/> says whether a machine has reported
    /// recently; a copy from a machine that has not, or one whose last scan could not read it, still
    /// counts, but every sentence it is in says how old it is.
    /// </summary>
    public static RepoSpread Of(RepoRow row, Func<MachineView, bool> isOnline, DateTimeOffset now)
    {
        if (row.Kind != EntryKind.GitRepo)
        {
            return RepoSpread.None;
        }

        var machineIds = row.Clones.Where(c => c.Git is not null).Select(c => c.Machine.MachineId)
            .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(id => id, StringComparer.OrdinalIgnoreCase).ToList();

        // One copy per working tree that is a repository's main one: a linked worktree is on another branch on purpose.
        var mains = row.Clones.Where(c => c.Git is not null && !c.IsLinkedWorktree).ToList();
        var copies = mains.Select(c =>
        {
            var sameMachine = mains.Count(o => o.Machine.MachineId == c.Machine.MachineId);
            var label = sameMachine > 1 ? $"{c.Machine.Machine.Hostname} ({c.DisplayName})" : c.Machine.Machine.Hostname;
            return new Copy(c, label, OldReason(c, isOnline, now));
        }).ToList();

        var all = Compare(copies);
        if (all.Count == 0)
        {
            return new RepoSpread(machineIds, []);
        }

        var current = Compare(copies.Where(c => c.Old is null).ToList());
        var result = all.Select(d =>
        {
            var stillThere = current.Any(c => c.Kind == d.Kind && c.Branch == d.Branch);
            return new CopyDifference(d.Kind, d.Text, d.InvolvesOld, !stillThere);
        }).ToList();
        return new RepoSpread(machineIds, result);
    }

    /// <summary>Why a copy's data is not current, in a few words. Null when it is.</summary>
    private static string? OldReason(CloneView clone, Func<MachineView, bool> isOnline, DateTimeOffset now)
    {
        if (!isOnline(clone.Machine))
        {
            return $"as of {Fmt.Ago(clone.Machine.LastSeenAt, now)}, offline";
        }

        return clone.Entry.StaleSince is { } since ? $"as of {Fmt.Ago(since, now)}, scan failed since" : null;
    }

    private sealed record Found(DifferenceKind Kind, string? Branch, string Text, bool InvolvesOld);

    private static List<Found> Compare(List<Copy> copies)
    {
        var found = new List<Found>();
        if (copies.Select(c => c.MachineId).Distinct(StringComparer.OrdinalIgnoreCase).Count() < 2)
        {
            return found;
        }

        // Different branches: two machines with different things checked out.
        if (AnyPair(copies, (a, b) => a.Ref != b.Ref))
        {
            var groups = copies.GroupBy(c => c.Ref, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Key} on {Names(g)}");
            found.Add(new Found(DifferenceKind.Branches, null, $"Different branches: {string.Join("; ", groups)}", copies.Any(c => c.Old is not null)));
        }

        // The same branch at different commits.
        foreach (var branch in copies.Where(c => c.OnBranch).GroupBy(c => c.Git.Branch!, StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var onIt = branch.Where(c => c.Git.HeadSha is not null).ToList();
            if (!AnyPair(onIt, (a, b) => !string.Equals(a.Git.HeadSha, b.Git.HeadSha, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }

            var shas = onIt.GroupBy(c => c.Git.HeadSha!, StringComparer.OrdinalIgnoreCase).Select(g => $"{Fmt.Sha(g.Key)} on {Names(g)}");
            found.Add(new Found(DifferenceKind.Commits, branch.Key, $"{branch.Key} is at different commits: {string.Join("; ", shas)}", onIt.Any(c => c.Old is not null)));
        }

        // Behind its upstream on one machine and not on another.
        var tracking = copies.Where(c => c.Tracks).ToList();
        var behind = tracking.Where(c => c.Git.Behind > 0).ToList();
        var level = tracking.Where(c => c.Git.Behind == 0).ToList();
        if (behind.Any(b => level.Any(l => !SameMachine(b, l))))
        {
            var behindText = string.Join(", ", behind.Select(c => $"{c.Named} ({c.Git.Behind} {(c.Git.Behind == 1 ? "commit" : "commits")} on {c.Ref})"));
            found.Add(new Found(DifferenceKind.Behind, null, $"Behind its upstream on {behindText}; up to date on {Names(level)}",
                behind.Concat(level).Any(c => c.Old is not null)));
        }

        return found;
    }

    private static bool SameMachine(Copy a, Copy b) => string.Equals(a.MachineId, b.MachineId, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when two copies on different machines satisfy <paramref name="differ"/>.</summary>
    private static bool AnyPair(IReadOnlyList<Copy> copies, Func<Copy, Copy, bool> differ)
    {
        for (var i = 0; i < copies.Count; i++)
        {
            for (var j = i + 1; j < copies.Count; j++)
            {
                if (!SameMachine(copies[i], copies[j]) && differ(copies[i], copies[j]))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string Names(IEnumerable<Copy> copies)
    {
        var names = copies.Select(c => c.Named).ToList();
        return names.Count <= 1 ? names.FirstOrDefault() ?? "" : $"{string.Join(", ", names[..^1])} and {names[^1]}";
    }

    /// <summary>
    /// Whether the only copy of a repo is fully pushed, from the safety verdict of each of its working
    /// trees on that machine (<see cref="RepoSafety"/>): a risk anywhere means work that is only there; an
    /// unknown means the verdict cannot say. Blockers (linked worktrees) and caveats (ignored files) are
    /// not about pushing and do not count against it.
    /// </summary>
    public static SingleCopyVerdict SingleCopy(string hostname, IReadOnlyList<SafetyAssessment> assessments)
    {
        var risks = assessments.SelectMany(a => a.Risks).ToList();
        if (risks.Count > 0)
        {
            return new SingleCopyVerdict($"only on {hostname}, not fully pushed", "danger", string.Join("\n", risks.Select(r => r.Text).Distinct()));
        }

        var unknowns = assessments.SelectMany(a => a.Reasons).Where(r => r.Effect == SafetyEffect.Unknown).ToList();
        if (assessments.Count == 0 || unknowns.Count > 0)
        {
            var why = unknowns.Count > 0 ? string.Join("\n", unknowns.Select(r => r.Text).Distinct()) : "No safety verdict for this copy.";
            return new SingleCopyVerdict($"only on {hostname}, not sure it is pushed", "warn", why);
        }

        return new SingleCopyVerdict($"only on {hostname}, fully pushed", "info", "Every commit, branch, tag and stash here is on a remote: losing this machine loses no git work.");
    }
}
