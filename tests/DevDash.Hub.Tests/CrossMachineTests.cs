using DevDash.Contracts;
using DevDash.Core.Safety;
using DevDash.Hub.Services;

namespace DevDash.Hub.Tests;

/// <summary>
/// The pure parts of the cross-machine view (PLAN §31): what differs between machines, which repos are on
/// one machine only, what "bring up to date" would pull, and where "Clone here" is offered.
/// </summary>
public class CrossMachineTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const string ShaA = "aaaaaaa1111111111111111111111111111111111";
    private const string ShaB = "bbbbbbb2222222222222222222222222222222222";
    private const string Url = "https://github.com/acme/widget.git";

    // ---- builders ------------------------------------------------------------------------------

    internal static MachineInfo Machine(string id, bool actions = true, bool cloneHere = false) => new()
    {
        MachineId = id,
        Hostname = id,
        Os = "macOS",
        AgentVersion = "0.8.4",
        ActionsEnabled = actions,
        AcceptsRefresh = true,
        AcceptsClone = actions,
        AcceptsPull = actions,
        AcceptsCloneHere = cloneHere ? true : null,
    };

    internal static GitState Git(string branch = "main", string sha = ShaA, int behind = 0, int ahead = 0, string? upstream = "origin/main",
        bool detached = false, bool linked = false, string commonDir = "/dev/widget/.git", int unstaged = 0, string url = Url) => new()
    {
        Branch = detached ? null : branch,
        Detached = detached,
        HeadSha = sha,
        Upstream = detached ? null : upstream,
        Ahead = ahead,
        Behind = behind,
        Unstaged = unstaged,
        IsLinkedWorktree = linked,
        CommonDir = commonDir,
        Remotes = [new RemoteInfo { Name = "origin", Url = url, Normalized = "github.com/acme/widget" }],
        Branches = detached ? [] : [new BranchInfo { Name = branch, Sha = sha, Upstream = upstream, Ahead = ahead, Behind = behind, IsCurrent = true }],
        Worktrees = [],
    };

    internal static DevEntry Entry(string path, GitState? git, DateTimeOffset? staleSince = null, string? error = null) => new()
    {
        Root = "/dev",
        Name = path.Split('/')[^1],
        Path = path,
        Kind = EntryKind.GitRepo,
        Git = git,
        StaleSince = staleSince,
        Error = error,
    };

    internal static MachineView View(MachineInfo machine, DateTimeOffset? seen = null, IReadOnlyList<string>? roots = null, params DevEntry[] entries) =>
        new(new MachineSnapshot { Machine = machine, ScannedAt = seen ?? Now, Roots = roots ?? ["/dev"], Entries = entries }, Now.AddDays(-30), seen ?? Now);

    private static CloneView Clone(MachineView view, DevEntry entry) => new(view, entry, null);

    private static RepoRow Row(params CloneView[] clones) => new()
    {
        Key = "github.com/acme/widget",
        Name = "widget",
        Owner = "acme",
        Kind = EntryKind.GitRepo,
        Clones = clones,
    };

    // ---- what differs --------------------------------------------------------------------------

    /// <summary>One case: the copies, and what the comparison should say.</summary>
    public sealed record SpreadCase(string Name, Func<RepoRow> Build, DifferenceKind[] Kinds, string[] Texts, bool OnlyOnOne = false, bool OnlyFromOldData = false)
    {
        public override string ToString() => Name;
    }

    private static readonly MachineView Alpha = View(Machine("alpha"));
    private static readonly MachineView Beta = View(Machine("beta"));
    private static readonly MachineView Delta = View(Machine("delta"), seen: Now.AddDays(-3)); // offline: last seen three days ago

    private static readonly SpreadCase[] SpreadCases =
    [
        new("level on two machines",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git())), Clone(Beta, Entry("/dev/widget", Git()))),
            [], []),
        new("same branch, different commit",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(sha: ShaA))), Clone(Beta, Entry("/dev/widget", Git(sha: ShaB)))),
            [DifferenceKind.Commits], ["main is at different commits: aaaaaaa on alpha; bbbbbbb on beta"]),
        new("different branches",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git())), Clone(Beta, Entry("/dev/widget", Git(branch: "feature/x", upstream: "origin/feature/x")))),
            [DifferenceKind.Branches], ["Different branches: feature/x on beta; main on alpha"]),
        new("one behind its upstream, the other not",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(sha: ShaA))), Clone(Beta, Entry("/dev/widget", Git(sha: ShaB, behind: 3)))),
            [DifferenceKind.Commits, DifferenceKind.Behind], ["Behind its upstream on beta (3 commits on main); up to date on alpha"]),
        new("both behind by the same: nothing differs",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(behind: 2))), Clone(Beta, Entry("/dev/widget", Git(behind: 2)))),
            [], []),
        new("detached HEAD against a branch",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(detached: true, sha: ShaB))), Clone(Beta, Entry("/dev/widget", Git()))),
            [DifferenceKind.Branches], ["Different branches: detached at bbbbbbb on alpha; main on beta"]),
        new("detached at the same commit on both: nothing differs",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(detached: true))), Clone(Beta, Entry("/dev/widget", Git(detached: true)))),
            [], []),
        new("a linked worktree on another branch does not count",
            () => Row(
                Clone(Alpha, Entry("/dev/widget", Git())),
                Clone(Alpha, Entry("/dev/widget.worktrees/fix", Git(branch: "fix", sha: ShaB, upstream: null, linked: true))),
                Clone(Beta, Entry("/dev/widget", Git()))),
            [], []),
        new("an offline machine's copy is compared, but said to be old",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(sha: ShaA))), Clone(Delta, Entry("/dev/widget", Git(sha: ShaB)))),
            [DifferenceKind.Commits], ["bbbbbbb on delta (as of 3d ago, offline)"], OnlyFromOldData: true),
        new("a stale entry is compared, but said to be old",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git())), Clone(Beta, Entry("/dev/widget", Git(branch: "dev", upstream: "origin/dev"), staleSince: Now.AddHours(-5), error: "git failed"))),
            [DifferenceKind.Branches], ["dev on beta (as of 5h ago, scan failed since)"], OnlyFromOldData: true),
        new("a repo on one machine only",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git(behind: 4)))),
            [], [], OnlyOnOne: true),
        new("two folders on one machine are not two machines",
            () => Row(Clone(Alpha, Entry("/dev/widget", Git())), Clone(Alpha, Entry("/dev/widget-copy", Git(branch: "old", sha: ShaB, commonDir: "/dev/widget-copy/.git")))),
            [], [], OnlyOnOne: true),
    ];

    public static TheoryData<string> SpreadNames => [.. SpreadCases.Select(c => c.Name)];

    [Theory]
    [MemberData(nameof(SpreadNames))]
    public void What_differs_across_machines(string name)
    {
        var test = SpreadCases.Single(c => c.Name == name);
        var spread = CrossMachine.Of(test.Build(), m => m.MachineId != "delta", Now);

        Assert.Equal(test.Kinds, spread.Differences.Select(d => d.Kind).ToArray());
        Assert.Equal(test.Kinds.Length > 0, spread.Differs);
        Assert.Equal(test.OnlyOnOne, spread.OnlyOnOne);
        foreach (var text in test.Texts)
        {
            Assert.Contains(spread.Differences, d => d.Text.Contains(text, StringComparison.Ordinal));
        }

        Assert.All(spread.Differences, d => Assert.Equal(test.OnlyFromOldData, d.OnlyFromOldData));
        if (test.OnlyFromOldData)
        {
            Assert.All(spread.Differences, d => Assert.True(d.InvolvesOldData));
        }
    }

    [Fact]
    public void A_difference_between_two_current_machines_is_not_called_old_because_a_third_is_offline()
    {
        var row = Row(
            Clone(Alpha, Entry("/dev/widget", Git(sha: ShaA))),
            Clone(Beta, Entry("/dev/widget", Git(sha: ShaB))),
            Clone(Delta, Entry("/dev/widget", Git(sha: ShaB))));

        var difference = Assert.Single(CrossMachine.Of(row, m => m.MachineId != "delta", Now).Differences);

        Assert.True(difference.InvolvesOldData);   // delta is in the sentence, with its age
        Assert.False(difference.OnlyFromOldData);  // but alpha and beta differ on their own
        Assert.Contains("beta and delta (as of 3d ago, offline)", difference.Text);
    }

    [Fact]
    public void Folders_that_are_not_repos_have_no_spread()
    {
        var row = Row(Clone(Alpha, Entry("/dev/widget", Git()))) with { Kind = EntryKind.NonGitFolder };
        Assert.Same(RepoSpread.None, CrossMachine.Of(row, _ => true, Now));
    }

    // ---- the only copy ----------------------------------------------------------------------------

    private static SafetyAssessment Assessment(params SafetyReason[] reasons) => new()
    {
        Verdict = reasons.Any(r => r.Effect == SafetyEffect.Risk) ? SafetyVerdict.AtRisk : reasons.Length > 0 ? SafetyVerdict.Unclear : SafetyVerdict.Safe,
        Reasons = reasons,
        Fingerprint = "x",
    };

    private static SafetyReason Reason(SafetyReasonKind kind, SafetyEffect effect, string text) => new() { Kind = kind, Effect = effect, Text = text };

    [Fact]
    public void The_only_copy_says_whether_it_is_fully_pushed_from_the_safety_verdict()
    {
        var pushed = CrossMachine.SingleCopy("alpha", [Assessment()]);
        Assert.Equal("only on alpha, fully pushed", pushed.Text);

        var unpushed = CrossMachine.SingleCopy("alpha", [Assessment(), Assessment(Reason(SafetyReasonKind.UnpushedCommits, SafetyEffect.Risk, "2 commits on main are on no remote"))]);
        Assert.Equal("only on alpha, not fully pushed", unpushed.Text);
        Assert.Equal("danger", unpushed.Class);
        Assert.Contains("2 commits on main", unpushed.Title);

        var unknown = CrossMachine.SingleCopy("alpha", [Assessment(Reason(SafetyReasonKind.OldAgent, SafetyEffect.Unknown, "The agent is too old to say"))]);
        Assert.Equal("only on alpha, not sure it is pushed", unknown.Text);

        // A main working tree with linked worktrees is "not sure" to remove, but nothing in it is unpushed.
        var blocked = CrossMachine.SingleCopy("alpha", [Assessment(Reason(SafetyReasonKind.LinkedWorktrees, SafetyEffect.Blocker, "It has a linked worktree"))]);
        Assert.Equal("only on alpha, fully pushed", blocked.Text);

        Assert.Equal("only on alpha, not sure it is pushed", CrossMachine.SingleCopy("alpha", []).Text);
    }

    // ---- bring up to date --------------------------------------------------------------------------

    private static RepoRow Repo(string name, MachineView machine, params DevEntry[] entries) => new()
    {
        Key = "github.com/acme/" + name,
        Name = name,
        Kind = EntryKind.GitRepo,
        Clones = entries.Select(e => new CloneView(machine, e, null)).ToList(),
    };

    private static DevEntry Behind(string name, int behind = 2, int ahead = 0, int unstaged = 0, string? upstream = null, DateTimeOffset? stale = null) =>
        Entry("/dev/" + name, Git(behind: behind, ahead: ahead, unstaged: unstaged, upstream: upstream ?? "origin/main", commonDir: $"/dev/{name}/.git") with
        {
            Worktrees = [new WorktreeInfo { Path = "/dev/" + name, Branch = "main" }],
        }, staleSince: stale);

    [Fact]
    public void Bring_up_to_date_lists_the_repos_whose_checked_out_branch_can_be_fast_forwarded_and_says_why_others_are_left_out()
    {
        var machine = Alpha;
        RepoRow[] rows =
        [
            Repo("plain", machine, Behind("plain", 3)),
            Repo("level", machine, Behind("level", 0)),
            Repo("diverged", machine, Behind("diverged", 2, ahead: 1)),
            Repo("dirty", machine, Behind("dirty", 1, unstaged: 2)),
            Repo("renamed", machine, Behind("renamed", 1, upstream: "origin/other")),
            Repo("stale", machine, Behind("stale", 1, stale: Now.AddHours(-2))),
            Repo("detached", machine, Entry("/dev/detached", Git(detached: true, behind: 1))),
            Repo("elsewhere", Beta, Behind("elsewhere", 5)), // another machine's
        ];

        var plan = CatchUp.Plan(machine, rows, online: true, Now);

        var item = Assert.Single(plan.Items);
        Assert.Equal("plain", item.Name);
        Assert.Equal(AgentAction.PullFastForward("/dev/plain", "origin", "main"), item.Action);
        Assert.Equal(3, item.Offer.Count);

        var reasons = plan.Skipped.ToDictionary(s => s.Name, s => s.Reason);
        Assert.Equal(["dirty", "diverged", "renamed", "stale"], reasons.Keys.Order().ToArray());
        Assert.Contains("diverged from origin/main: 1 ahead and 2 behind", reasons["diverged"]);
        Assert.Contains("2 uncommitted changes", reasons["dirty"]);
        Assert.Contains("not a branch of the same name", reasons["renamed"]);
        Assert.Contains("could not read it", reasons["stale"]);
    }

    [Fact]
    public void Bring_up_to_date_offers_nothing_on_an_offline_machine()
    {
        var plan = CatchUp.Plan(Delta, [Repo("plain", Delta, Behind("plain", 3))], online: false, Now);

        Assert.Empty(plan.Items);
        Assert.Contains("delta is offline (seen 3d ago)", plan.Offline);
    }

    [Fact]
    public void Bring_up_to_date_pulls_a_branch_checked_out_in_a_worktree_through_its_repository_once()
    {
        WorktreeInfo[] trees = [new() { Path = "/dev/w", Branch = "main" }, new() { Path = "/dev/w.worktrees/rel", Branch = "release" }];
        BranchInfo[] branches =
        [
            new() { Name = "main", Upstream = "origin/main", IsCurrent = true },
            new() { Name = "release", Upstream = "origin/release", Behind = 2 },
        ];
        var main = Entry("/dev/w", Git(commonDir: "/dev/w/.git") with { Branches = branches, Worktrees = trees });
        var linked = Entry("/dev/w.worktrees/rel", Git(branch: "release", upstream: "origin/release", behind: 2, linked: true, commonDir: "/dev/w/.git") with { Branches = branches, Worktrees = trees });

        var plan = CatchUp.Plan(Alpha, [Repo("w", Alpha, main, linked)], online: true, Now);

        var item = Assert.Single(plan.Items);
        Assert.Equal(AgentAction.PullFastForward("/dev/w", "origin", "release"), item.Action); // through the main working tree, as the Pull button does
        Assert.Equal("/dev/w.worktrees/rel", item.WorkingTree);
        Assert.Empty(plan.Skipped);
    }

    [Fact]
    public void Bring_up_to_date_leaves_out_a_repo_mid_merge_or_with_a_stale_index_lock_and_says_why()
    {
        var merging = Behind("merging", 2) with { Git = Behind("merging", 2).Git! with { InProgress = new GitOperationState { Operation = GitOperationState.Rebase } } };
        var locked = Behind("locked", 1) with { Git = Behind("locked", 1).Git! with { InProgress = new GitOperationState { IndexLockSince = Now.AddHours(-2) } } };
        var busyNow = Behind("busy-now", 1) with { Git = Behind("busy-now", 1).Git! with { InProgress = new GitOperationState { IndexLockSince = Now.AddMinutes(-1) } } };

        var plan = CatchUp.Plan(Alpha, [Repo("merging", Alpha, merging), Repo("locked", Alpha, locked), Repo("busy-now", Alpha, busyNow)], online: true, Now);

        Assert.Equal("busy-now", Assert.Single(plan.Items).Name); // a lock a minute old is a git running now, not a leftover
        var reasons = plan.Skipped.ToDictionary(s => s.Name, s => s.Reason);
        Assert.Equal("A rebase is in progress there. Finish or abort it first.", reasons["merging"]);
        Assert.Contains("index.lock has been there since 2h ago", reasons["locked"]);
    }

    [Theory]
    [InlineData(GitOperationState.Merge, null, "merge in progress")]
    [InlineData(GitOperationState.Am, null, "git am in progress")]
    [InlineData(GitOperationState.Bisect, 30, "bisect in progress|stale index.lock")]
    [InlineData(null, 30, "stale index.lock")]
    [InlineData(null, 2, "")]
    public void A_working_tree_says_what_git_is_in_the_middle_of(string? operation, int? lockMinutes, string chips)
    {
        var git = Git() with { InProgress = new GitOperationState { Operation = operation, IndexLockSince = lockMinutes is { } m ? Now.AddMinutes(-m) : null } };

        Assert.Equal(chips, string.Join("|", GitBusy.Chips(git, Now, Now).Select(c => c.Text)));
        Assert.Empty(GitBusy.Chips(Git(), Now, Now)); // an agent before 0.9.0 sends nothing
    }

    // ---- clone here --------------------------------------------------------------------------------

    [Fact]
    public void Clone_here_proposes_the_first_scan_root_and_the_folder_name_other_machines_use()
    {
        var beta = View(Machine("beta", cloneHere: true), roots: ["/Users/me/code", "/Users/me/other"], entries: OtherRepo("git@github.com:acme/other.git"));
        var alpha = View(Machine("alpha"), entries: Entry("/dev/widget-main", Git()));
        var row = Repo("widget", alpha, alpha.Snapshot.Entries[0]);

        var offer = CloneHere.Offer(row, beta, [alpha, beta])!;

        Assert.Equal("/Users/me/code/widget-main", offer.Path);
        Assert.Equal(Url, offer.Remote.Url);
        Assert.Null(offer.Blocked);
        Assert.Equal(AgentAction.CloneInto("/Users/me/code/widget-main", Url), offer.ActionFor(offer.Path));

        // The machine that has it, and a repo with no hosted remote, get no offer.
        Assert.Null(CloneHere.Offer(row, alpha, [alpha, beta]));
        Assert.Null(CloneHere.Offer(row with { Key = "local:alpha:/dev/widget-main" }, beta, [alpha, beta]));
    }

    /// <summary>Another repo on a machine: what makes its agent take a clone from that repo's host and owner.</summary>
    private static DevEntry OtherRepo(string url, string normalized = "github.com/acme/other") =>
        Entry("/dev/other", Git(url: url, commonDir: "/dev/other/.git") with { Remotes = [new RemoteInfo { Name = "origin", Url = url, Normalized = normalized }] });

    [Fact]
    public void Clone_here_needs_a_repo_from_the_same_host_and_owner_on_the_machine()
    {
        var alpha = View(Machine("alpha"), entries: Entry("/dev/widget", Git()));
        var row = Repo("widget", alpha, alpha.Snapshot.Entries[0]);

        // An agent that takes Clone here, with nothing from that owner: the hub does not queue what it would refuse.
        var empty = View(Machine("beta", cloneHere: true));
        var none = CloneHere.Offer(row, empty, [alpha, empty])!;
        Assert.Contains("it has none from github.com/acme", none.Blocked);
        Assert.Contains("has none from github.com/acme", CloneHere.Refusal(empty, AgentAction.CloneInto("/dev/widget", Url), [alpha, empty]));

        var stranger = View(Machine("beta", cloneHere: true), entries: OtherRepo("https://github.com/someone-else/other.git", "github.com/someone-else/other"));
        Assert.Contains("it has none from github.com/acme", CloneHere.Offer(row, stranger, [alpha, stranger])!.Blocked);

        // One repo of that owner there, over either transport, is enough.
        foreach (var url in new[] { "https://github.com/Acme/other.git", "git@github.com:acme/other.git" })
        {
            var beta = View(Machine("beta", cloneHere: true), entries: OtherRepo(url));
            var offer = CloneHere.Offer(row, beta, [alpha, beta])!;
            Assert.Null(offer.Blocked);
            Assert.False(offer.AgentKnowsUrl);
            Assert.Null(CloneHere.Refusal(beta, AgentAction.CloneInto("/dev/widget", Url), [alpha, beta]));
        }

        // An agent before 0.9.0 with that same repo still refuses a URL it does not have.
        var old = View(Machine("beta"), entries: OtherRepo("https://github.com/acme/other.git"));
        Assert.Contains("Update the agent", CloneHere.Offer(row, old, [alpha, old])!.Blocked);
    }

    [Fact]
    public void Clone_here_is_not_offered_over_plain_http()
    {
        const string http = "http://git.example.com/acme/widget.git";
        var alpha = View(Machine("alpha"), entries: Entry("/dev/widget", Git(url: http) with { Remotes = [new RemoteInfo { Name = "origin", Url = http, Normalized = "git.example.com/acme/widget" }] }));
        var row = Repo("widget", alpha, alpha.Snapshot.Entries[0]) with { Key = "git.example.com/acme/widget" };
        var beta = View(Machine("beta", cloneHere: true), entries: OtherRepo("http://git.example.com/acme/other.git", "git.example.com/acme/other"));

        Assert.Contains("only clones over https or ssh", CloneHere.Offer(row, beta, [alpha, beta])!.Blocked);
    }

    [Fact]
    public void Clone_here_on_a_windows_machine_uses_its_separator()
    {
        Assert.Equal(@"C:\src\widget", CloneHere.Join(@"C:\src\", "widget"));
        Assert.Equal("/dev/widget", CloneHere.Join("/dev/", "widget"));
    }

    [Fact]
    public void Clone_here_says_update_the_agent_when_the_agent_would_refuse_a_url_it_does_not_know()
    {
        var alpha = View(Machine("alpha"), entries: Entry("/dev/widget", Git()));
        var row = Repo("widget", alpha, alpha.Snapshot.Entries[0]);

        var old = CloneHere.Offer(row, View(Machine("beta")), [alpha])!;
        Assert.Contains("only clones a URL one of its own repos already uses", old.Blocked);
        Assert.Contains("Update the agent", old.Blocked);

        // An agent whose own scan already has the URL (another repo of its has it as a remote) takes it today.
        var knows = View(Machine("beta"), entries: Entry("/dev/fork", Git(url: Url, commonDir: "/dev/fork/.git") with
        {
            Remotes = [new RemoteInfo { Name = "upstream", Url = Url, Normalized = "github.com/acme/widget" }, new RemoteInfo { Name = "origin", Url = "https://github.com/me/fork.git", Normalized = "github.com/me/fork" }],
        }));
        var offer = CloneHere.Offer(row, knows, [alpha, knows])!;
        Assert.True(offer.AgentKnowsUrl);
        Assert.Null(offer.Blocked);
    }

    [Theory]
    [InlineData("/dev/widget", "already has something at /dev/widget")]
    [InlineData("/elsewhere/widget", "not inside a folder beta scans")]
    [InlineData("widget", "Give a full path")]
    [InlineData("/dev/../etc/widget", "Give a full path")]
    [InlineData("", "Give a full path")]
    [InlineData("/dev/new-name", null)]
    [InlineData("/dev/sub/new-name", null)] // the agent decides whether that depth is one it scans
    public void Clone_here_checks_the_folder_against_the_machines_last_report(string path, string? problem)
    {
        var beta = View(Machine("beta", cloneHere: true), entries: Entry("/dev/widget", Git(url: "https://github.com/acme/other.git") with
        {
            Remotes = [new RemoteInfo { Name = "origin", Url = "https://github.com/acme/other.git", Normalized = "github.com/acme/other" }],
        }));

        var found = CloneHere.PathProblem(beta, path);

        if (problem is null)
        {
            Assert.Null(found);
        }
        else
        {
            Assert.Contains(problem, found);
        }
    }
}
