using DevDash.Agent;
using DevDash.Agent.Git;
using DevDash.Contracts;
using DevDash.Tests.Shared;
using Microsoft.Extensions.Logging.Abstractions;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// §29: a fetch that fails is tried again after 10 minutes, then 20, 40… never later than the interval, and the
/// snapshot says when fetching last worked and why it does not now. Remotes are folders under the temp folder.
/// </summary>
public sealed class FetchHealthTests : IDisposable
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(4);

    private readonly string _root = Directory.CreateTempSubdirectory("devdash-fetch-").FullName;
    private readonly TestClock _clock = new(new DateTimeOffset(2026, 12, 1, 8, 0, 0, TimeSpan.Zero));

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

    [Theory]
    [InlineData(1, 10)]
    [InlineData(2, 20)]
    [InlineData(3, 40)]
    [InlineData(4, 80)]
    [InlineData(5, 160)]
    [InlineData(6, 240)] // capped at the interval
    [InlineData(60, 240)]
    public void A_failed_fetch_waits_ten_minutes_then_twice_as_long_each_time_up_to_the_interval(int failures, int minutes) =>
        Assert.Equal(TimeSpan.FromMinutes(minutes), FetchService.Backoff(failures, Interval));

    [Theory]
    [InlineData("fatal: unable to access 'https://example.com/a.git/': Could not resolve host: example.com", FetchProblems.Offline)]
    [InlineData("ssh: connect to host example.com port 22: Network is unreachable\nfatal: Could not read from remote repository.", FetchProblems.Offline)]
    [InlineData("remote: Repository not found.\nfatal: repository 'https://example.com/a.git/' not found", FetchProblems.RemoteGone)]
    [InlineData("fatal: '/srv/gone.git' does not appear to be a git repository", FetchProblems.RemoteGone)]
    [InlineData("git@example.com: Permission denied (publickey).\nfatal: Could not read from remote repository.", FetchProblems.Authentication)]
    [InlineData("fatal: could not read Username for 'https://example.com': terminal prompts disabled", FetchProblems.Authentication)]
    [InlineData("remote: Invalid username or password.\nfatal: Authentication failed for 'https://example.com/a.git/'", FetchProblems.Authentication)]
    [InlineData("git fetch was not run: this repository's own config (/r/.git/config) sets core.sshcommand, which could run a program.", FetchProblems.Refused)]
    [InlineData("error: something else entirely", FetchProblems.Other)]
    public void Fetch_failures_are_told_apart_by_what_git_said(string stderr, string problem) =>
        Assert.Equal(problem, FetchService.Classify(new GitResult(128, "", stderr, false)));

    [Fact]
    public void A_timeout_is_its_own_kind_and_the_message_keeps_the_reason_without_credentials()
    {
        Assert.Equal(FetchProblems.TimedOut, FetchService.Classify(new GitResult(-1, "", "git --quiet timed out after 60s", true)));

        var described = FetchService.Describe(new GitResult(128, "", "remote: Invalid username or password.\nfatal: Authentication failed for 'https://user:s3cret@example.com/a.git/'\n", false));
        Assert.DoesNotContain("s3cret", described);
        Assert.StartsWith("remote: Invalid username or password.", described);

        // git's closing line adds nothing to the reason before it.
        Assert.Equal("git@example.com: Permission denied (publickey).",
            FetchService.Describe(new GitResult(128, "", "git@example.com: Permission denied (publickey).\nfatal: Could not read from remote repository.\n\nPlease make sure you have the correct access rights\nand the repository exists.\n", false)));
        Assert.Equal("git fetch exited with 128", FetchService.Describe(new GitResult(128, "", "", false)));
        Assert.True(FetchService.Describe(new GitResult(1, "", new string('x', 1000), false)).Length <= 201);
    }

    /// <summary>A clone whose remote is a folder that can be taken away and put back.</summary>
    private (string Repo, string CommonDir, string Origin) Clone()
    {
        var seed = Path.Combine(_root, "seed");
        Directory.CreateDirectory(seed);
        TempRepo.Run(seed, "init", "-q", "-b", "main");
        File.WriteAllText(Path.Combine(seed, "a.txt"), "a");
        TempRepo.Run(seed, "add", ".");
        TempRepo.Run(seed, "commit", "-q", "-m", "first");
        var origin = Path.Combine(_root, "origin.git");
        TempRepo.Run(_root, "clone", "-q", "--bare", seed, origin);
        var repo = Path.Combine(_root, "clone");
        TempRepo.Run(_root, "clone", "-q", origin, repo);
        File.Delete(Path.Combine(repo, ".git", "FETCH_HEAD")); // as if never fetched since the clone
        return (repo, Path.Combine(repo, ".git"), origin);
    }

    private FetchService Service() => new(new GitRunner(), new TestOptions(new AgentOptions
    {
        AutoFetch = new AutoFetchOptions { Enabled = true, IntervalHours = 4, TimeoutSeconds = 60 },
    }), NullLogger<FetchService>.Instance, _clock);

    [Fact]
    public async Task A_fetch_that_fails_is_retried_on_the_backoff_and_reported_until_it_works_again()
    {
        var (repo, commonDir, origin) = Clone();
        var fetch = Service();
        var away = origin + ".away";
        Directory.Move(origin, away); // the remote is unreachable, as just after wake

        Assert.False(await fetch.FetchIfDueAsync(repo, commonDir, hasRemotes: true, CancellationToken.None));
        var failing = fetch.Health(commonDir, hasRemotes: true)!;
        Assert.Equal((1, FetchProblems.RemoteGone, _clock.Now), (failing.Failures, failing.Problem, failing.LastAttemptAt));
        Assert.Equal(_clock.Now.AddMinutes(10), failing.NextAttemptAt);
        Assert.Contains("does not appear to be a git repository", failing.LastError);
        Assert.Null(failing.LastSuccessAt);

        // Not again before the backoff has run out: a scan five minutes later does not fetch.
        _clock.Now = _clock.Now.AddMinutes(5);
        Assert.False(await fetch.FetchIfDueAsync(repo, commonDir, true, CancellationToken.None));
        Assert.Equal(1, fetch.Health(commonDir, true)!.Failures);

        // Ten minutes after the first try it is tried, fails, and the next wait is twenty.
        _clock.Now = _clock.Now.AddMinutes(5);
        Assert.False(await fetch.FetchIfDueAsync(repo, commonDir, true, CancellationToken.None));
        Assert.Equal((2, _clock.Now.AddMinutes(20)), (fetch.Health(commonDir, true)!.Failures, fetch.Health(commonDir, true)!.NextAttemptAt));

        // The network is back: the next try works, the error is gone, and the next fetch is an interval away.
        Directory.Move(away, origin);
        _clock.Now = _clock.Now.AddMinutes(20);
        Assert.True(await fetch.FetchIfDueAsync(repo, commonDir, true, CancellationToken.None));
        var working = fetch.Health(commonDir, true)!;
        Assert.Equal((0, (string?)null, (string?)null), (working.Failures, working.Problem, working.LastError));
        Assert.NotNull(working.LastSuccessAt); // the agent's own success, or FETCH_HEAD's time if that is newer
        Assert.False(await fetch.FetchIfDueAsync(repo, commonDir, true, CancellationToken.None));
    }

    [Fact]
    public async Task A_refresh_fetches_whatever_the_backoff_says_and_nothing_is_reported_when_fetching_is_off()
    {
        var (repo, commonDir, origin) = Clone();
        var fetch = Service();
        Directory.Move(origin, origin + ".away");
        await fetch.FetchIfDueAsync(repo, commonDir, true, CancellationToken.None);

        var forced = new ForcedFetch(_clock.Now.AddSeconds(1));
        _clock.Now = _clock.Now.AddMinutes(1);
        Assert.False(await fetch.FetchIfDueAsync(repo, commonDir, true, CancellationToken.None, forced));
        Assert.Single(forced.Failures);
        Assert.Equal(2, fetch.Health(commonDir, true)!.Failures);

        Assert.Null(fetch.Health(commonDir, hasRemotes: false));
        var off = new FetchService(new GitRunner(), new TestOptions(new AgentOptions { AutoFetch = new AutoFetchOptions { Enabled = false } }), NullLogger<FetchService>.Instance, _clock);
        Assert.Null(off.Health(commonDir, true));
    }
}
