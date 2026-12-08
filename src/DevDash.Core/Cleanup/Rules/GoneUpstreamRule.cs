using DevDash.Contracts;
using static DevDash.Core.Cleanup.RuleHelpers;

namespace DevDash.Core.Cleanup.Rules;

/// <summary>Branches tracking a remote branch that has been deleted (usually after a PR merge).</summary>
public sealed class GoneUpstreamRule : ICleanupRule
{
    public string Id => "gone-upstream";
    public string Title => "Branches whose upstream is gone";
    public string Description => "The remote branch was deleted, typically after its PR merged. The local branch is left behind.";

    public IEnumerable<Finding> Evaluate(CleanupContext context)
    {
        foreach (var repo in context.Repositories())
        {
            var git = repo.Git;
            var checkedOut = CheckedOutBranches(git);
            var path = MainPath(repo);

            foreach (var branch in git.Branches.Where(b => b.UpstreamGone))
            {
                var isCheckedOut = checkedOut.Contains(branch.Name);
                var merged = branch.MergedIntoDefault == true;
                var squashed = !merged && branch.SquashMergedInto is not null;
                var explanation = $"{branch.Upstream} no longer exists on the remote. "
                    + (merged
                        ? $"The branch is merged into {git.DefaultBranch}, so deleting it loses nothing."
                        : squashed
                            ? $"It was squash-merged: its change is on the trunk as {branch.SquashMergedInto![..7]}, so deleting it loses nothing although git does not see it as merged."
                            : "It is not merged into the default branch locally, and the agent could not prove it was squash-merged, so its commits may exist only here. Look at them before deleting anything; DevDash does not suggest a forced delete for it.")
                    + (isCheckedOut ? " It is currently checked out; switch away first." : "");

                yield return this.ForClone(repo,
                    merged || squashed ? FindingSeverity.Low : FindingSeverity.Medium,
                    $"{repo.Entry.Name}: upstream gone for {branch.Name}",
                    explanation,
                    [
                        Inspect("Recent commits on the branch", GitCmd(path, $"log --oneline -10 {Quote(branch.Name)}")),
                        .. !merged && git.DefaultBranch is { } target && target != branch.Name
                            ? [Inspect($"Commits not in {target}", GitCmd(path, "log --oneline " + Range(target, branch.Name)))]
                            : Array.Empty<FindingCommand>(),
                        .. merged
                            // Only the safe delete is ever offered to an agent, and not for a branch that is checked out.
                            ? [Fix("Delete the merged branch", GitCmd(path, $"branch -d {Quote(branch.Name)}"),
                                isCheckedOut ? null : AgentAction.DeleteBranches(path, [branch.Name]))]
                            : squashed && !isCheckedOut && DevDash.Core.Git.CommitLogParser.IsSha(branch.Sha)
                                // Proven squash-merged: a forced delete loses nothing, but only of the commit the
                                // agent checked. If the branch has moved since the scan, the guard stops it.
                                ? [Fix("Force-delete (its change is already on the trunk; only while the branch is still at the scanned commit)", PinnedForceDelete(path, branch))]
                                // Not proven merged: no delete is suggested at all, not even in a copied script.
                                : Array.Empty<FindingCommand>(),
                    ],
                    branch.Name).ActiveAt(branch.LastCommitDate);
            }
        }
    }

    /// <summary>
    /// <c>git branch -D</c>, run only when the branch still points at the commit the scan saw:
    /// <c>[ "$(git rev-parse --verify --quiet refs/heads/x)" = sha ] &amp;&amp; git branch -D x</c>.
    /// </summary>
    public static string PinnedForceDelete(string path, BranchInfo branch) =>
        $"[ \"$({GitCmd(path, $"rev-parse --verify --quiet {Quote("refs/heads/" + branch.Name)}")})\" = {branch.Sha} ] && {GitCmd(path, $"branch -D {Quote(branch.Name)}")}";
}

