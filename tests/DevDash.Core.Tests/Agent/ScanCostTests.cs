using DevDash.Agent;
using DevDash.Agent.Git;
using DevDash.Agent.Scanning;
using DevDash.Contracts;
using DevDash.Core.Git;
using DevDash.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// §29: what a scan costs (<see cref="ScanCost"/>, <see cref="ScanHealth"/>), the one ref listing that replaced
/// seven, the retry of an entry whose git timed out, and why a scan's timing never makes a rescan push.
/// Repositories are throwaway ones under the temp folder.
/// </summary>
public sealed class ScanCostTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(60);

    private readonly string _root = Directory.CreateTempSubdirectory("devdash-cost-").FullName;

    public void Dispose()
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }

    /// <summary>A clock whose timestamps only move when told: durations in these tests are exact.</summary>
    private sealed class SteppingClock : TimeProvider
    {
        public long Ticks { get; set; }

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Ticks;

        public override DateTimeOffset GetUtcNow() => new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

        public void Advance(TimeSpan by) => Ticks += by.Ticks;
    }

    // ---- the recorder ---------------------------------------------------------------------------

    [Theory]
    [InlineData(new[] { "status", "--porcelain=v2" }, "git status")]
    [InlineData(new[] { "--no-optional-locks", "stash", "list", "--format=%H" }, "git stash list")]
    [InlineData(new[] { "-c", "gc.auto=0", "fetch", "--prune", "--quiet" }, "git fetch")]
    [InlineData(new[] { "log", "--format=%H", "--branches", "HEAD", "--not", "--remotes" }, "git log --not --remotes")]
    [InlineData(new[] { "log", "--cherry-mark", "--right-only", "a...b" }, "git log --cherry-mark")]
    [InlineData(new[] { "log", "-1", "--format=%H" }, "git log -1")]
    [InlineData(new[] { "for-each-ref", "--merged=origin/main", "refs/heads" }, "git for-each-ref --merged")]
    [InlineData(new[] { "ls-files", "-v", "-s", "-z" }, "git ls-files -v")]
    [InlineData(new[] { "ls-remote", "--tags", "--refs", "--", "origin" }, "git ls-remote")]
    public void Git_calls_are_added_up_by_command_never_by_path_or_ref(string[] args, string name) =>
        Assert.Equal(name, ScanCost.GitName(args));

    [Theory]
    [InlineData(new[] { "thread", "list", "--project", "/home/me/Developer/secret-client", "--json" }, "t3 thread list")]
    [InlineData(new[] { "thread", "show", "8a1d3c52-7f0e-4b6a-9c41-2d5e6f708192", "--json" }, "t3 thread show")]
    [InlineData(new[] { "--version" }, "t3 --version")]
    [InlineData(new[] { "app", "/home/me/Developer/secret-client" }, "t3 app")]
    public void T3_calls_are_added_up_by_command_never_by_path_or_id(string[] args, string name) =>
        Assert.Equal(name, DevDash.Agent.T3Code.T3Cli.CostName(args));

    [Fact]
    public async Task Outside_a_scan_nothing_is_recorded_and_inside_one_each_entry_gets_its_own_calls()
    {
        Assert.Null(ScanCost.Start("git status"));
        Assert.Null(ScanCost.BeginEntry("/dev/a"));

        var clock = new SteppingClock();
        var health = await RecordAsync(clock);

        Assert.Equal(6, health.GitCalls);
        Assert.Equal(2, health.GitTimeouts);
        Assert.Equal(["/dev/slow", "/dev/fast"], health.SlowestEntries.Select(e => e.Path));
        Assert.Equal((5000L, 4, 2), (health.SlowestEntries[0].Ms, health.SlowestEntries[0].GitCalls, health.SlowestEntries[0].GitTimeouts));

        var status = health.Commands.Single(c => c.Name == "git status");
        Assert.Equal((3, 4500L, 3000L, 1), (status.Calls, status.TotalMs, status.MaxMs, status.TimedOut));
        Assert.Equal("git status", health.Commands[0].Name); // costliest first
        Assert.Contains(health.Commands, c => c.Name == "tree walk" && c.TotalMs == 700);
    }

    private static async Task<ScanHealth> RecordAsync(SteppingClock clock)
    {
        var cost = ScanCost.Begin(clock);
        await EntryAsync("/dev/slow", 3000, timedOut: true);
        await EntryAsync("/dev/fast", 500, timedOut: false);
        return cost.Summarise(clock.GetUtcNow(), TimeSpan.FromSeconds(9), parallelism: 4, retried: 1, null, null);

        async Task EntryAsync(string path, int statusMs, bool timedOut)
        {
            await Task.Yield();
            var entry = ScanCost.BeginEntry(path)!;
            var start = clock.Ticks;
            using (var status = ScanCost.Start("git status")!)
            {
                clock.Ticks = start + TimeSpan.FromMilliseconds(statusMs).Ticks;
                status.Finish(timedOut);
            }

            if (timedOut)
            {
                using var fetch = ScanCost.Start("git fetch")!;
                fetch.Finish(true);
                using var again = ScanCost.Start("git status")!;
                clock.Ticks = start + TimeSpan.FromMilliseconds(statusMs + 1000).Ticks;
            }

            using (ScanCost.Start("git remote -v"))
            {
            }

            using (ScanCost.Start("tree walk"))
            {
                clock.Ticks += TimeSpan.FromMilliseconds(350).Ticks;
            }

            clock.Ticks = start + TimeSpan.FromMilliseconds(timedOut ? 5000 : 800).Ticks;
            entry.Stop();
            Assert.Equal(timedOut ? 1 : 0, entry.LocalTimeouts); // the fetch that timed out is the network's, not the machine's
        }
    }

    [Fact]
    public async Task The_summary_is_a_handful_of_rows_however_many_entries_and_commands_there_were()
    {
        var clock = new SteppingClock();
        var health = await ManyAsync(clock);

        Assert.Equal(ScanHealth.MaxRows, health.SlowestEntries.Count);
        Assert.Equal(ScanHealth.MaxRows, health.Commands.Count);
        Assert.Equal(40, health.GitCalls);
        Assert.Equal("/dev/r39", health.SlowestEntries[0].Path);
    }

    private static async Task<ScanHealth> ManyAsync(SteppingClock clock)
    {
        var cost = ScanCost.Begin(clock);
        for (var i = 0; i < 40; i++)
        {
            await OneAsync(i);
        }

        return cost.Summarise(clock.GetUtcNow(), TimeSpan.FromSeconds(1), 4, 0, null, null);

        async Task OneAsync(int i)
        {
            await Task.Yield();
            var entry = ScanCost.BeginEntry($"/dev/r{i:00}")!;
            using (ScanCost.Start($"git command{i % 12}"))
            {
                clock.Advance(TimeSpan.FromMilliseconds(i));
            }

            entry.Stop();
        }
    }

    // ---- the one ref listing ----------------------------------------------------------------------

    /// <summary>
    /// A clone with branches tracking and not tracking, a branch ahead, remote branches, a develop line, tags
    /// (light and annotated) and origin/HEAD: everything the seven separate listings used to read.
    /// </summary>
    private string Repository()
    {
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(seed);
        TempRepo.Run(seed, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(seed, "a.txt"), "a");
        TempRepo.Run(seed, "add", ".");
        TempRepo.Run(seed, "commit", "-q", "-m", "first", "--date=2026-11-01T10:00:00Z");
        TempRepo.Run(seed, "branch", "develop");
        TempRepo.Run(seed, "branch", "release/1.0");
        TempRepo.Run(seed, "tag", "v1.0");
        var origin = Path.Combine(_root, "origin.git");
        TempRepo.Run(_root, "clone", "-q", "--bare", seed, origin);
        var repo = Path.Combine(_root, "clone");
        TempRepo.Run(_root, "clone", "-q", origin, repo);
        TempRepo.Run(repo, "checkout", "-q", "-b", "feature/x");
        File.WriteAllText(Path.Combine(repo, "b.txt"), "b with a \u001f in it? no: plain");
        TempRepo.Run(repo, "add", ".");
        TempRepo.Run(repo, "commit", "-q", "-m", "feature work: subject");
        TempRepo.Run(repo, "tag", "-a", "local-annotated", "-m", "note");
        TempRepo.Run(repo, "branch", "--track", "develop", "origin/develop");
        TempRepo.Run(repo, "checkout", "-q", "main");
        return repo;
    }

    [Fact]
    public async Task The_one_listing_gives_exactly_what_the_separate_listings_gave()
    {
        var repo = Repository();
        var git = new GitRunner();
        async Task<string> Run(params string[] args) => (await git.RunAsync(repo, args, Timeout)).StdOut;

        var refs = RefListing.Parse(await Run(RefListing.Args));

        // Branches: the same parser, the same lines.
        Assert.Equal(
            System.Text.Json.JsonSerializer.Serialize(ForEachRefParser.Parse(await Run("for-each-ref", "--format=" + ForEachRefParser.Format, "refs/heads"))),
            System.Text.Json.JsonSerializer.Serialize(refs.Branches()));

        // The graph's and the heatmap's cache keys, byte for byte.
        Assert.Equal(await Run("for-each-ref", "--format=%(objectname)%1f%(refname)%1f%(refname:short)", "refs/heads", "refs/remotes"), refs.GraphText());
        Assert.Equal(await Run("for-each-ref", "--format=%(objectname) %(refname)", "refs/heads", "refs/remotes", "refs/tags"), refs.ActivityText());

        // Tags, with the tag object of an annotated tag.
        var tags = (await Run("for-each-ref", "--format=%(objectname)%1f%(refname)", "refs/tags")).Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Split('\u001f')).Select(f => (f[1]["refs/tags/".Length..], f[0])).ToList();
        Assert.Equal(tags, refs.Tags());
        Assert.Equal(2, tags.Count);

        // origin/HEAD, and the trunk the squash check compares with.
        Assert.Equal((await Run("symbolic-ref", "--short", "refs/remotes/origin/HEAD")).Trim(), refs.OriginHead());
        Assert.Equal((await Run("rev-parse", "--verify", "--quiet", "refs/remotes/origin/main^{commit}")).Trim(), refs.CommitOf("refs/remotes/origin/main"));
        Assert.Null(refs.CommitOf("refs/remotes/origin/nothing"));
        Assert.Equal(long.Parse((await Run("log", "-1", "--format=%ct", "--end-of-options", "origin/develop")).Trim()), refs.CommitTime("refs/remotes/origin/develop"));

        // Remote branches: newest first, without origin/HEAD.
        Assert.Equal(["origin/develop", "origin/main", "origin/release/1.0"], refs.RemoteBranches([new RemoteInfo { Name = "origin", Url = "x" }]).Select(b => b.Name).Order());
        Assert.All(refs.RemoteBranches([new RemoteInfo { Name = "origin", Url = "x" }]), b => Assert.Equal("origin", b.Remote));
    }

    [Fact]
    public async Task A_local_branch_that_shadows_the_remote_one_and_a_dangling_origin_HEAD_read_as_git_reads_them()
    {
        var repo = Repository();
        var git = new GitRunner();
        async Task<GitResult> Run(params string[] args) => await git.RunAsync(repo, args, Timeout);

        // A local branch called origin/main: git's --short then says remotes/origin/main, and so must the listing.
        TempRepo.Run(repo, "branch", "origin/main");
        var refs = RefListing.Parse((await Run(RefListing.Args)).StdOut);
        Assert.Equal((await Run("symbolic-ref", "--short", "refs/remotes/origin/HEAD")).StdOut.Trim(), refs.OriginHead());
        Assert.Equal("remotes/origin/main", refs.OriginHead());

        // origin/HEAD pointing at a branch that is gone: for-each-ref leaves it out, so the scan asks symbolic-ref as before.
        TempRepo.Run(repo, "symbolic-ref", "refs/remotes/origin/HEAD", "refs/remotes/origin/gone");
        Assert.Null(RefListing.Parse((await Run(RefListing.Args)).StdOut).OriginHead());
    }

    [Fact]
    public async Task A_scan_lists_the_refs_once_per_working_tree_and_says_what_it_cost()
    {
        var repo = Repository();
        var worktree = Path.Combine(_root, "clone-wt");
        TempRepo.Run(repo, "worktree", "add", "-q", worktree, "feature/x");
        var scanner = Scanner(_root);

        var snapshot = await scanner.ScanAsync(new ScanRequest(AllowFetch: false, SizeMode.CachedOnly), CancellationToken.None);

        var health = Assert.IsType<ScanHealth>(snapshot.Health);
        Assert.Equal(snapshot.ScanDurationMs, health.DurationMs);
        Assert.True(health.GitCalls > 0);
        Assert.Equal(0, health.Retried);
        Assert.All(snapshot.Entries, e => Assert.NotNull(e.ScanMs));
        Assert.Contains(health.SlowestEntries, e => e.Path == repo);

        // One plain for-each-ref per working tree: the listing. (--merged is counted on its own.)
        var all = await CommandsOfOneScanAsync(_root);
        var workingTrees = Directory.EnumerateDirectories(_root).Count(d => Path.Exists(Path.Combine(d, ".git")));
        Assert.Equal(3, workingTrees); // the seed, the clone and its worktree
        Assert.Equal(workingTrees, all.Single(c => c.Name == "git for-each-ref").Calls);
        // origin/HEAD comes from the listing; only the seed, which has no origin, still asks symbolic-ref (and is told no).
        Assert.Equal(1, all.Single(c => c.Name == "git symbolic-ref").Calls);
    }

    /// <summary>Every command one fresh scan ran, not only the costliest few that go in the snapshot.</summary>
    private static async Task<IReadOnlyList<CommandCost>> CommandsOfOneScanAsync(string root)
    {
        var options = Options(root);
        var git = new GitRunner();
        var repos = new RepoScanner(git, new FetchService(git, options, NullLogger<FetchService>.Instance), options);
        IReadOnlyList<CommandCost> commands = [];
        await Task.Run(async () =>
        {
            var cost = ScanCost.Begin(TimeProvider.System);
            foreach (var path in Directory.EnumerateDirectories(root).Where(d => Path.Exists(Path.Combine(d, ".git"))))
            {
                await repos.ScanAsync(path, allowFetch: false, CancellationToken.None);
            }

            commands = cost.Commands();
        });
        return commands;
    }

    private static TestOptions Options(string root, int gitTimeoutSeconds = 30) => new(new AgentOptions
    {
        Roots = [root],
        MachineId = "test-machine",
        AutoFetch = new AutoFetchOptions { Enabled = false },
        GitTimeoutSeconds = gitTimeoutSeconds,
        MaxParallelism = 4,
        Toolchains = new DevDash.Agent.Toolchains.ToolchainOptions { Enabled = false },
        T3 = new DevDash.Agent.T3Code.T3Options { Enabled = false },
    });

    private MachineScanner Scanner(string root, GitRunner? git = null, int gitTimeoutSeconds = 30)
    {
        var options = Options(root, gitTimeoutSeconds);
        git ??= new GitRunner();
        var fetch = new FetchService(git, options, NullLogger<FetchService>.Instance);
        return new MachineScanner(new RepoScanner(git, fetch, options), new SizeCache(Path.Combine(_root, $"sizes-{Guid.NewGuid():N}.json")), options, NullLogger<MachineScanner>.Instance);
    }

    // ---- timeouts under load ----------------------------------------------------------------------

    [UnixFact("a shell script stands in for a git that hangs")]
    public async Task An_entry_whose_git_timed_out_in_the_parallel_pass_is_scanned_again_on_its_own()
    {
        var root = Directory.CreateDirectory(Path.Combine(_root, "roots")).FullName;
        foreach (var name in (string[])["one", "two"])
        {
            var path = Path.Combine(root, name);
            Directory.CreateDirectory(path);
            TempRepo.Run(path, "init", "-q", "-b", "main");
            File.WriteAllText(Path.Combine(path, "f.txt"), name);
            TempRepo.Run(path, "add", ".");
            TempRepo.Run(path, "commit", "-q", "-m", "first");
        }

        // A git that hangs on the first status it is asked for in "two", as a busy machine would, and is itself after.
        var marker = Path.Combine(_root, "hung-once");
        var script = Path.Combine(_root, "slow-git");
        File.WriteAllText(script, $$"""
            #!/bin/sh
            case "$PWD" in
              */two)
                for a in "$@"; do
                  if [ "$a" = "status" ] && [ ! -e '{{marker}}' ]; then : > '{{marker}}'; exec sleep 60; fi
                done ;;
            esac
            exec git "$@"
            """.Replace("\r\n", "\n"));
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var snapshot = await Scanner(root, new GitRunner(script), gitTimeoutSeconds: 3).ScanAsync(new ScanRequest(AllowFetch: false, SizeMode.CachedOnly), CancellationToken.None);

        Assert.Equal(1, snapshot.Health!.Retried);
        Assert.True(snapshot.Health.GitTimeouts >= 1);
        var two = snapshot.Entries.Single(e => e.Name == "two");
        Assert.Equal(EntryKind.GitRepo, two.Kind); // read on the second try, not left unreadable
        Assert.Null(two.Error);
        Assert.Null(two.StaleSince);
    }

    // ---- what a scan's timing must not change ------------------------------------------------------

    [Fact]
    public void How_long_an_entry_took_never_makes_a_rescan_look_changed()
    {
        var entry = new DevEntry { Root = "/dev", Name = "a", Path = "/dev/a", ScanMs = 120, Children = [new DevEntry { Root = "/dev", Name = "b", Path = "/dev/a/b", ScanMs = 5 }] };
        Assert.True(AgentWorker.SameEntry(entry, entry with { ScanMs = 9000, Children = [entry.Children[0] with { ScanMs = 1 }] }));
        Assert.False(AgentWorker.SameEntry(entry, entry with { Error = "x" }));
    }

    [Fact]
    public void A_failed_full_scan_is_reported_with_the_last_snapshot_and_stays_in_later_ones()
    {
        var clock = new TestClock(new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero));
        var options = Options(_root);
        var git = new GitRunner();
        var scanner = new MachineScanner(new RepoScanner(git, new FetchService(git, options, NullLogger<FetchService>.Instance), options),
            new SizeCache(Path.Combine(_root, "sizes.json")), options, NullLogger<MachineScanner>.Instance, clock);
        var last = new MachineSnapshot
        {
            Machine = new MachineInfo { MachineId = "m", Hostname = "m" },
            ScannedAt = clock.Now.AddMinutes(-20),
            Entries = [new DevEntry { Root = "/dev", Name = "a", Path = "/dev/a" }],
            Health = new ScanHealth { ScannedAt = clock.Now.AddMinutes(-20), DurationMs = 1234 },
        };

        Assert.Null(scanner.RecordFailure("first scan", null)); // nothing to show yet: no empty snapshot is pushed
        var reported = scanner.RecordFailure(new string('x', 400), last)!;

        Assert.Equal(last.Entries, reported.Entries);
        Assert.Equal(last.ScannedAt, reported.ScannedAt);
        Assert.Equal(1234, reported.Health!.DurationMs);
        Assert.Equal(clock.Now, reported.Health.LastErrorAt);
        Assert.Equal(301, reported.Health.LastError!.Length); // cut short
        Assert.Equal((reported.Health.LastError, clock.Now), scanner.LastError);
    }
}
