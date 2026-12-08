using DevDash.Contracts;

namespace DevDash.Hub.Services;

/// <summary>A chip for a working tree that git is in the middle of something in.</summary>
public sealed record GitBusyChip(string Text, string Class, string Title);

/// <summary>
/// What <see cref="GitState.InProgress"/> means for the pages (PLAN §31): a merge, rebase, cherry-pick,
/// revert, <c>git am</c> or bisect left in progress, and an <c>index.lock</c> old enough to be left over
/// rather than a git command running at that moment. Pure. Agents before 0.9.0 send nothing, so nothing shows.
/// </summary>
public static class GitBusy
{
    /// <summary>A lock this much older than the scan that saw it is taken to be left behind by a git that crashed or was killed.</summary>
    public static readonly TimeSpan StaleLockAfter = TimeSpan.FromMinutes(10);

    /// <summary>When the lock is stale as of <paramref name="scannedAt"/>: since when. Null when there is none, or it is recent.</summary>
    public static DateTimeOffset? StaleLock(GitState git, DateTimeOffset scannedAt) =>
        git.InProgress?.IndexLockSince is { } since && scannedAt - since >= StaleLockAfter ? since : null;

    public static IReadOnlyList<GitBusyChip> Chips(GitState git, DateTimeOffset scannedAt, DateTimeOffset now)
    {
        var chips = new List<GitBusyChip>();
        if (git.InProgress is { HasOperation: true } busy)
        {
            chips.Add(new GitBusyChip($"{busy.Describe()} in progress", "danger",
                $"A {busy.Describe()} was started here and not finished. Finish it, or abort it, before anything else is done in this working tree."));
        }

        if (StaleLock(git, scannedAt) is { } since)
        {
            chips.Add(new GitBusyChip("stale index.lock", "warn",
                $".git/index.lock has been there since {Fmt.Ago(since, now)}: git commands that write the index fail until it is removed. Make sure no git is running there, then delete it."));
        }

        return chips;
    }

    /// <summary>Why nothing should be run in the working tree right now, or null.</summary>
    public static string? Blocker(GitState git, DateTimeOffset scannedAt, DateTimeOffset now)
    {
        if (git.InProgress is { HasOperation: true } busy)
        {
            return $"A {busy.Describe()} is in progress there. Finish or abort it first.";
        }

        return StaleLock(git, scannedAt) is { } since
            ? $"Its .git/index.lock has been there since {Fmt.Ago(since, now)}, so git would refuse. Remove it once no git is running there."
            : null;
    }
}
