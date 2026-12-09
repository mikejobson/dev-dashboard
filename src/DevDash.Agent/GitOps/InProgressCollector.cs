using DevDash.Contracts;

namespace DevDash.Agent.GitOps;

/// <summary>
/// Reads what git is in the middle of in one working tree (PLAN §31): the marker files a merge, rebase,
/// cherry-pick, revert, <c>git am</c> or bisect leaves in the working tree's own git folder, and a leftover
/// <c>index.lock</c>. File checks only, no git call, and nothing is written. Called once per scanned
/// working tree from <c>RepoScanner</c>, after the scan's own git calls have finished (so the scan's own
/// short-lived lock is gone).
/// </summary>
public static class InProgressCollector
{
    /// <param name="gitDir">The working tree's git folder (<c>git rev-parse --git-dir</c>): <c>.git</c>, or <c>.git/worktrees/name</c> for a linked worktree.</param>
    /// <returns>Null when nothing is in progress and there is no lock, or the folder cannot be read.</returns>
    public static GitOperationState? Collect(string gitDir)
    {
        try
        {
            var operation = Operation(gitDir);
            var lockFile = new FileInfo(Path.Combine(gitDir, "index.lock"));
            DateTimeOffset? lockSince = lockFile.Exists ? new DateTimeOffset(lockFile.LastWriteTimeUtc, TimeSpan.Zero) : null;
            return operation is null && lockSince is null ? null : new GitOperationState { Operation = operation, IndexLockSince = lockSince };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static string? Operation(string gitDir)
    {
        bool File(string name) => System.IO.File.Exists(Path.Combine(gitDir, name));
        bool Dir(string name) => Directory.Exists(Path.Combine(gitDir, name));

        // git's own order (wt-status.c): a rebase or am first, then a merge, cherry-pick, revert; bisect can run alongside.
        if (Dir("rebase-merge"))
        {
            return GitOperationState.Rebase;
        }

        if (Dir("rebase-apply"))
        {
            return File(Path.Combine("rebase-apply", "applying")) ? GitOperationState.Am : GitOperationState.Rebase;
        }

        if (File("MERGE_HEAD"))
        {
            return GitOperationState.Merge;
        }

        if (File("CHERRY_PICK_HEAD"))
        {
            return GitOperationState.CherryPick;
        }

        if (File("REVERT_HEAD"))
        {
            return GitOperationState.Revert;
        }

        return File("BISECT_LOG") ? GitOperationState.Bisect : null;
    }
}
