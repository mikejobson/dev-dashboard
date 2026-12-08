using DevDash.Contracts;
using DevDash.Core.Cleanup;
using DevDash.Core.Cleanup.Rules;
using DevDash.Core.Safety;
using static DevDash.Core.Tests.Cleanup.Build;

namespace DevDash.Core.Tests.Cleanup;

/// <summary>Entries the agent could not read, state carried over from an earlier scan, and machines that went quiet.</summary>
public class StaleAndUnreadableTests
{
    [Fact]
    public void A_worktree_the_agent_could_not_read_is_not_called_an_orphan_and_gets_no_delete()
    {
        var unreadable = Folder("feature-x") with { Error = "git --ignored timed out after 30s" };
        var context = Context(Machine("mac", Folder("widget.worktrees", EntryKind.WorktreeContainer, unreadable, Folder("leftover"))));

        var findings = new StaleWorktreeRule().Evaluate(context).ToList();

        var read = Assert.Single(findings, f => f.Title.Contains("feature-x", StringComparison.Ordinal));
        Assert.Equal("Worktree folder could not be read: widget.worktrees/feature-x", read.Title);
        Assert.DoesNotContain("no longer knows", read.Explanation);
        Assert.Empty(Fixes(read));
        Assert.DoesNotContain(read.Commands, c => c.Command.StartsWith("rm ", StringComparison.Ordinal));

        // A folder with no error is still an orphan, as before.
        var orphan = Assert.Single(findings, f => f.Title.Contains("leftover", StringComparison.Ordinal));
        Assert.Equal("rm -rf '/dev/widget.worktrees/leftover'", Fix(orphan).Command);
    }

    [Fact]
    public void A_repo_the_agent_could_not_read_is_not_called_a_non_git_folder()
    {
        var unreadable = Folder("widget") with { Error = "git timed out" };

        var finding = Assert.Single(new NonGitFolderRule().Evaluate(Context(Machine("mac", unreadable))));

        Assert.Equal("Could not be read: widget", finding.Title);
        Assert.Empty(Fixes(finding));
    }

    private static DevEntry StaleRepo() =>
        Repo("widget", GitOf(with: g => g with
        {
            Branches = [Branch("main", "origin/main", merged: true, current: true), Branch("done", merged: true)],
        })) with { StaleSince = DaysAgo(2), Error = "git --ignored timed out after 30s" };

    [Fact]
    public void No_fix_is_offered_from_state_an_earlier_scan_left()
    {
        var context = Context(Machine("mac", StaleRepo()));

        var finding = Assert.Single(new CleanupEngine().Evaluate(context), f => f.RuleId == "merged-branch");

        Assert.Empty(Fixes(finding));
        Assert.NotEmpty(Inspects(finding));
        Assert.Contains("latest scan could not read this repository", finding.Explanation);
        Assert.Empty(CleanupScript.Build("Merged", [finding], Now));
    }

    [Fact]
    public void No_fix_is_offered_from_an_offline_machine()
    {
        var git = GitOf(with: g => g with { Branches = [Branch("main", "origin/main", merged: true, current: true), Branch("done", merged: true)] });
        var context = Context(Machine("mac", Repo("widget", git)), Machine("pc", Repo("widget", git))) with
        {
            OfflineMachines = new HashSet<string>(["PC"], StringComparer.OrdinalIgnoreCase),
        };

        var findings = new CleanupEngine().Evaluate(context).Where(f => f.RuleId == "merged-branch").ToList();

        Assert.NotEmpty(Fixes(findings.Single(f => f.MachineId == "mac")));
        var offline = findings.Single(f => f.MachineId == "pc");
        Assert.Empty(Fixes(offline));
        Assert.Contains("has not reported recently", offline.Explanation);
    }

    [Fact]
    public void Stale_state_is_never_safe_to_remove()
    {
        var entry = Repo("widget", GitOf(with: g => g with
        {
            Branches = g.Branches.Select(b => b with { OnRemote = true }).ToList(),
            Safety = new SafetyFacts { BranchesChecked = true, HeadOnRemote = true },
        }));
        Assert.Equal(SafetyVerdict.Safe, RepoSafety.Assess(entry, Now).Verdict);

        var stale = RepoSafety.Assess(entry with { StaleSince = DaysAgo(1), Error = "timed out" }, Now);

        Assert.Equal(SafetyVerdict.Unclear, stale.Verdict);
        Assert.Contains("timed out", Assert.Single(stale.Reasons).Text);
    }
}
