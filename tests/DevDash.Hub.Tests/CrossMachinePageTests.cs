using System.Net;
using System.Security.Claims;
using System.Text.RegularExpressions;
using DevDash.Contracts;
using DevDash.Hub.Data;
using DevDash.Hub.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// The cross-machine view on the real hub (PLAN §31): the Local page's filters, offline columns, "Clone
/// here" and "bring up to date", and what the hub will queue for them. No agent runs; the tests play it
/// through <see cref="ActionQueue"/>.
/// </summary>
public class CrossMachinePageTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private const string ShaA = "aaaaaaa1111111111111111111111111111111111";
    private const string ShaB = "bbbbbbb2222222222222222222222222222222222";

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static GitState Git(string repo, string branch = "main", string sha = ShaA, int behind = 0, int unstaged = 0, bool remote = true) => new()
    {
        Branch = branch,
        HeadSha = sha,
        Upstream = remote ? "origin/" + branch : null,
        Behind = behind,
        Unstaged = unstaged,
        DefaultBranch = "main",
        CommonDir = $"/dev/{repo}/.git",
        LastCommit = new CommitInfo { Sha = sha, Date = Now.AddDays(-3), Subject = "work", Author = "me" },
        Remotes = remote ? [new RemoteInfo { Name = "origin", Url = $"https://github.com/acme/{repo}.git", Normalized = $"github.com/acme/{repo}" }] : [],
        Branches = [new BranchInfo { Name = branch, Sha = sha, Upstream = remote ? "origin/" + branch : null, Behind = behind, IsCurrent = true, OnRemote = remote, UnpushedCount = remote ? null : 3, LastCommitDate = Now.AddDays(-3) }],
        Worktrees = [new WorktreeInfo { Path = "/dev/" + repo, Branch = branch }],
        Safety = new SafetyFacts { BranchesChecked = true, HeadOnRemote = remote },
    };

    private static DevEntry Repo(string name, GitState git, string root = "/dev") => new()
    {
        Root = root,
        Name = name,
        Path = $"{root}/{name}",
        Kind = EntryKind.GitRepo,
        Git = git,
        LastModified = Now.AddDays(-3),
    };

    private static MachineInfo Machine(string id, bool actions = true, bool cloneHere = false) => new()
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

    /// <summary>
    /// Four machines. alpha and beta are online with actions on (beta's agent takes "Clone here"); gamma is
    /// online with actions off; delta last reported three days ago.
    /// widget: beta is behind and at another commit. gadget: different branches. ledger: differs only
    /// against offline delta. solo: only on alpha, pushed. scratch: only on beta, no remote. notes: behind
    /// on beta, with changes.
    /// </summary>
    private static async Task<(HubFactory Factory, Clock Clock)> SeededAsync()
    {
        var clock = new Clock(Now.AddDays(-3));
        var factory = new HubFactory { Time = clock };
        var store = factory.Services.GetRequiredService<SnapshotStore>();

        async Task Report(MachineInfo machine, params DevEntry[] entries) =>
            await store.IngestAsync(new MachineSnapshot { Machine = machine, ScannedAt = clock.Now, Roots = ["/dev"], Entries = entries });

        await Report(Machine("delta"), Repo("ledger", Git("ledger", sha: ShaB)), Repo("widget", Git("widget")));
        clock.Now = Now;
        await Report(Machine("alpha"),
            Repo("widget", Git("widget")),
            Repo("gadget", Git("gadget")),
            Repo("ledger", Git("ledger")),
            Repo("solo", Git("solo")));
        await Report(Machine("beta", cloneHere: true),
            Repo("widget", Git("widget", sha: ShaB, behind: 2)),
            Repo("gadget", Git("gadget", branch: "feature/x")),
            Repo("scratch", Git("scratch", remote: false)),
            Repo("notes", Git("notes", behind: 1, unstaged: 2)));
        await Report(Machine("gamma", actions: false), Repo("gadget", Git("gadget")));
        return (factory, clock);
    }

    private static async Task<string> PageAsync(HubFactory factory, string url)
    {
        var response = await factory.CreateClient().GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
    }

    private static bool Shows(string html, string repo) => html.Contains($"<strong>{repo}</strong>", StringComparison.Ordinal);

    [Fact]
    public async Task Local_says_in_words_what_differs_and_which_repos_are_on_one_machine()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var html = await PageAsync(factory, "/local");

        Assert.Contains("widget", html);
        Assert.Contains("main is at different commits: aaaaaaa on alpha and delta (as of 3d ago, offline); bbbbbbb on beta", html);
        Assert.Contains("Behind its upstream on beta (2 commits on main); up to date on alpha and delta (as of 3d ago, offline)", html);
        Assert.Contains("Different branches: feature/x on beta; main on alpha and gamma", html);
        Assert.Matches(new Regex("bbbbbbb on delta \\(as of 3d ago, offline\\)\\s*<span class=\"chip muted\"[^>]*>may be out of date</span>"), html);
        Assert.Contains("only on alpha, fully pushed", html);
        Assert.Contains("only on beta, not fully pushed", html);
    }

    [Fact]
    public async Task The_filters_keep_the_repos_that_differ_or_are_on_one_machine()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var differs = await PageAsync(factory, "/local?differs=1");
        Assert.True(Shows(differs, "widget") && Shows(differs, "gadget") && Shows(differs, "ledger"));
        Assert.False(Shows(differs, "solo") || Shows(differs, "scratch") || Shows(differs, "notes"));
        Assert.Contains("aria-pressed=\"true\" title=\"Repos whose copies", differs);

        var single = await PageAsync(factory, "/local?single=1");
        Assert.True(Shows(single, "solo") && Shows(single, "scratch") && Shows(single, "notes"));
        Assert.False(Shows(single, "widget") || Shows(single, "gadget"));
    }

    [Fact]
    public async Task Every_filter_and_the_search_are_in_the_address()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var html = await PageAsync(factory, "/local?differs=1&behind=1&q=wid");

        Assert.Contains("value=\"wid\"", html); // the search box comes back from the address
        Assert.True(Shows(html, "widget"));
        Assert.False(Shows(html, "gadget")); // differs, but does not match the search
        Assert.Matches(new Regex("class=\"toggle on\" aria-pressed=\"true\"[^>]*>Behind</button>"), html);
        Assert.Matches(new Regex("class=\"toggle \" aria-pressed=\"false\"[^>]*>Dirty</button>"), html);

        // Sorting keeps every filter.
        Assert.Contains("href=\"http://localhost/local?sort=name&q=wid&behind=1&differs=1\"", html);

        // An unknown value is off, not an error.
        Assert.True(Shows(await PageAsync(factory, "/local?differs=maybe"), "solo"));
    }

    [Fact]
    public async Task An_offline_machine_says_so_in_its_column_and_offers_nothing()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var html = await PageAsync(factory, "/local");

        Assert.Contains("offline · seen 3d ago", html);
        Assert.Matches(new Regex("<th[^>]*class=\"xm-head machine-offline\""), html);
        Assert.Contains("data-label=\"delta · offline\"", html);
        Assert.DoesNotContain("Bring up to date", Regex.Match(html, "<th[^>]*machine-offline[^>]*>.*?</th>", RegexOptions.Singleline).Value);
    }

    [Fact]
    public async Task Clone_here_is_offered_only_where_the_machine_can_be_asked()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var html = await PageAsync(factory, "/local");

        // beta takes clones of repos other machines have; gamma has actions off; delta is offline; alpha's agent is 0.8.4.
        Assert.Contains("Clone https://github.com/acme/solo.git into /dev/solo on beta. You confirm first.", html);
        Assert.DoesNotContain("on gamma. You confirm first.", html);
        Assert.DoesNotContain("on delta. You confirm first.", html);
        Assert.Contains("The agent on alpha only clones a URL one of its own repos already uses", html); // shown, disabled, with the fix
        Assert.Contains("Update the agent to one that takes clones of repos your other machines have.", html);
    }

    [Fact]
    public async Task The_hub_queues_a_clone_here_only_from_a_known_remote_into_a_free_folder_it_scans()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;
        var queue = factory.Services.GetRequiredService<ActionQueue>();

        async Task Refused(string machine, AgentAction action, string because)
        {
            var outcome = await queue.QueueAsync(machine, action, "me");
            Assert.False(outcome.Ok);
            Assert.Contains(because, outcome.Error);
        }

        await Refused("beta", AgentAction.CloneInto("/dev/solo", "https://github.com/evil/solo.git"), "no other machine has a repo with that remote");
        await Refused("beta", AgentAction.CloneInto("/dev/widget2", "https://github.com/acme/widget.git"), "beta already has github.com/acme/widget at /dev/widget");
        await Refused("beta", AgentAction.CloneInto("/dev/scratch", "https://github.com/acme/solo.git"), "beta already has something at /dev/scratch");
        await Refused("beta", AgentAction.CloneInto("/tmp/solo", "https://github.com/acme/solo.git"), "not inside a folder beta scans");
        await Refused("gamma", AgentAction.CloneInto("/dev/solo", "https://github.com/acme/solo.git"), "has not enabled agent actions");
        await Refused("delta", AgentAction.CloneInto("/dev/solo", "https://github.com/acme/solo.git"), "offline");
        await Refused("alpha", AgentAction.CloneInto("/dev/scratch", "https://github.com/acme/scratch.git"), "no other machine has a repo with that remote"); // scratch has no remote
        Assert.Empty(await queue.RecentAsync());

        var outcome = await queue.QueueAsync("beta", AgentAction.CloneInto("/dev/solo", "https://github.com/acme/solo.git"), "me");
        Assert.True(outcome.Ok, outcome.Error);
        var claimed = Assert.Single(await queue.ClaimAsync("beta"));
        Assert.Equal("git clone -- 'https://github.com/acme/solo.git' '/dev/solo'", AgentActions.CommandLine(claimed.Action));
    }

    [Fact]
    public async Task An_agent_that_only_clones_urls_it_knows_is_never_sent_one_it_does_not()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var outcome = await factory.Services.GetRequiredService<ActionQueue>().QueueAsync("alpha", AgentAction.CloneInto("/dev/notes", "https://github.com/acme/notes.git"), "me");

        Assert.False(outcome.Ok);
        Assert.Contains("Update the agent", outcome.Error);
    }

    [Fact]
    public async Task Bring_up_to_date_is_in_the_machine_header_with_what_it_would_pull()
    {
        var (factory, _) = await SeededAsync();
        using var _f = factory;

        var html = await PageAsync(factory, "/local");

        Assert.Contains(">Bring up to date (1)</button>", html);
        Assert.Contains("Fast-forward 1 repo on beta whose checked-out branch is behind its upstream. You see the list and confirm first.", html);
    }

    [Fact]
    public async Task A_merge_left_in_progress_shows_on_local_and_on_the_repo_page()
    {
        var (factory, clock) = await SeededAsync();
        using var _f = factory;
        var store = factory.Services.GetRequiredService<SnapshotStore>();
        await store.IngestAsync(new MachineSnapshot
        {
            Machine = Machine("beta", cloneHere: true),
            ScannedAt = clock.Now,
            Roots = ["/dev"],
            Entries = [Repo("widget", Git("widget", sha: ShaB, behind: 2) with { InProgress = new GitOperationState { Operation = GitOperationState.Merge, IndexLockSince = clock.Now.AddHours(-1) } })],
        });

        foreach (var page in (string[])["/local", "/repo?key=github.com%2Facme%2Fwidget"])
        {
            var html = await PageAsync(factory, page);
            Assert.Contains(">merge in progress</span>", html);
            Assert.Contains(">stale index.lock</span>", html);
        }

        // widget was beta's only repo behind; now that it is mid-merge, there is nothing to bring up to date, only the reason.
        var local = await PageAsync(factory, "/local");
        Assert.DoesNotContain(">Bring up to date (", local);
        Assert.Contains(">1 behind, by hand</button>", local);
    }

    private sealed class Login : AuthenticationStateProvider
    {
        public override Task<AuthenticationState> GetAuthenticationStateAsync() =>
            Task.FromResult(new AuthenticationState(new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, "me")], "test"))));
    }

    [Fact]
    public async Task Bring_up_to_date_queues_each_pull_on_its_own_and_says_honestly_that_they_run_one_after_another()
    {
        var (factory, clock) = await SeededAsync();
        using var _f = factory;
        var store = factory.Services.GetRequiredService<SnapshotStore>();
        var queue = factory.Services.GetRequiredService<ActionQueue>();

        // beta now has three repos behind.
        await store.IngestAsync(new MachineSnapshot
        {
            Machine = Machine("beta"),
            ScannedAt = clock.Now,
            Roots = ["/dev"],
            Entries = [Repo("widget", Git("widget", sha: ShaB, behind: 2)), Repo("gadget", Git("gadget", behind: 4)), Repo("ledger", Git("ledger", behind: 1))],
        });
        var rows = await factory.Services.GetRequiredService<RepoCatalog>().GetAsync();
        var beta = store.Get("beta")!;
        var plan = CatchUp.Plan(beta, rows, store.IsOnline(beta), clock.Now);
        Assert.Equal(["gadget", "ledger", "widget"], plan.Items.Select(i => i.Name).ToArray());

        // ledger is gone from beta by the time the user confirms: that one pull is refused, as its own button would be.
        await store.IngestAsync(new MachineSnapshot
        {
            Machine = Machine("beta"),
            ScannedAt = clock.Now,
            Roots = ["/dev"],
            Entries = [Repo("widget", Git("widget", sha: ShaB, behind: 2)), Repo("gadget", Git("gadget", behind: 4))],
        });

        var board = new CatchUpBoard(new ActionBoard(queue, new Login()), clock);
        var batch = await board.QueueAsync(store.Get("beta")!, plan.Items);

        var progress = board.Progress(batch);
        Assert.Equal(["next", "not queued", "waiting, 2nd in line"], progress.Select(p => p.Text).ToArray());
        Assert.Contains("no longer reports a repository at /dev/ledger", progress[1].Detail);
        Assert.Equal("0 of 3 done, 2 waiting, 1 failed", CatchUpBoard.Summary(progress));
        Assert.Equal("Updating 0/3, 1 failed", CatchUpBoard.Short(progress));

        // One action per claim: the agent takes gadget's pull alone.
        var first = Assert.Single(await queue.ClaimAsync("beta"));
        Assert.Equal(AgentAction.PullFastForward("/dev/gadget", "origin", "main"), first.Action);
        progress = await ProgressAsync(queue, clock, batch);
        Assert.Equal(["running now", "not queued", "waiting, next in line"], progress.Select(p => p.Text).ToArray());

        Assert.True(await queue.CompleteAsync("beta", first.Id, new ActionResultRequest { Succeeded = true, ExitCode = 0, Output = "Fast-forwarded" }));
        var second = Assert.Single(await queue.ClaimAsync("beta"));
        Assert.True(await queue.CompleteAsync("beta", second.Id, new ActionResultRequest { Succeeded = false, ExitCode = 1, Output = "Not a fast-forward any more" }));

        progress = await ProgressAsync(queue, clock, batch);
        Assert.Equal(["done", "not queued", "failed"], progress.Select(p => p.Text).ToArray());
        Assert.Equal("Not a fast-forward any more", progress[2].Detail);
        Assert.Equal("1 of 3 done, 2 failed", CatchUpBoard.Summary(progress));
        Assert.Equal("Updated 1/3, 2 failed", CatchUpBoard.Short(progress)); // the header button's few words
        Assert.All(await queue.RecentAsync(), a => Assert.Equal("me", a.QueuedBy)); // each one recorded with who asked
    }

    private static async Task<IReadOnlyList<CatchUpProgress>> ProgressAsync(ActionQueue queue, TimeProvider clock, CatchUpBatch batch)
    {
        var actions = new ActionBoard(queue, new Login());
        await actions.LoadAsync();
        return new CatchUpBoard(actions, clock).Progress(batch);
    }
}
