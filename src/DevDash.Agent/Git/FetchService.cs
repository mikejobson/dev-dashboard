using System.Collections.Concurrent;
using DevDash.Contracts;
using DevDash.Core.Git;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DevDash.Agent.Git;

/// <summary>
/// A fetch asked for by a refresh from the dashboard: fetch now, whatever the interval says, but only
/// once per repository since <see cref="Since"/>, so a repository and its linked worktrees fetch once.
/// It never overrides <c>Agent:AutoFetch:Enabled</c>: a machine with fetching off does not fetch.
/// </summary>
public sealed class ForcedFetch(DateTimeOffset since)
{
    private int _fetched;

    public DateTimeOffset Since => since;

    /// <summary>How many repositories were fetched.</summary>
    public int Fetched => Volatile.Read(ref _fetched);

    /// <summary>One line per fetch that failed.</summary>
    public ConcurrentQueue<string> Failures { get; } = new();

    internal void Succeeded() => Interlocked.Increment(ref _fetched);
}

/// <summary>
/// Decides when a repository is due for <c>git fetch --prune --quiet</c>, runs it, and remembers how it went
/// (<see cref="Health"/>). A fetch that works is repeated after <c>Agent:AutoFetch:IntervalHours</c>. One that
/// fails (offline just after wake, an expired token) is tried again after <see cref="FirstRetry"/>, then twice
/// as long each time, never longer than the interval: ahead/behind counts do not go stale for hours because
/// the network was not up yet. State is per shared <c>.git</c> directory, so linked worktrees fetch once.
/// </summary>
public sealed class FetchService
{
    /// <summary>How long after a failed fetch the first retry waits. It doubles with each failure in a row.</summary>
    public static readonly TimeSpan FirstRetry = TimeSpan.FromMinutes(10);

    private const int MaxErrorLength = 200;

    private readonly GitRunner _git;
    private readonly IOptionsMonitor<AgentOptions> _options;
    private readonly ILogger<FetchService> _logger;
    private readonly TimeProvider _time;

    private readonly ConcurrentDictionary<string, State> _states = new(StringComparer.Ordinal);

    /// <summary>One repository's fetches. Guarded by its own lock.</summary>
    private sealed class State
    {
        public readonly Lock Lock = new();
        public DateTimeOffset? LastAttempt;
        public DateTimeOffset? LastSuccess;
        public int Failures;
        public string? LastError;
        public string? Problem;
        public bool Running;
    }

    public FetchService(GitRunner git, IOptionsMonitor<AgentOptions> options, ILogger<FetchService> logger, TimeProvider? time = null)
    {
        _git = git;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    /// <summary>How long to wait after <paramref name="failures"/> failed fetches in a row: 10 minutes, doubling, at most <paramref name="interval"/>.</summary>
    public static TimeSpan Backoff(int failures, TimeSpan interval)
    {
        if (failures <= 0)
        {
            return interval;
        }

        var wait = FirstRetry * Math.Pow(2, Math.Min(failures - 1, 20));
        return wait < interval ? wait : interval;
    }

    /// <summary>Fetches when auto-fetch is on and the repository is due (see the class). Never throws.</summary>
    /// <param name="forced">A refresh asked for from the dashboard: skips the interval and any backoff, not the on/off switch.</param>
    public async Task<bool> FetchIfDueAsync(string repoPath, string commonDir, bool hasRemotes, CancellationToken ct, ForcedFetch? forced = null)
    {
        var options = _options.CurrentValue.AutoFetch;
        if (!options.Enabled || !hasRemotes)
        {
            return false;
        }

        var state = _states.GetOrAdd(commonDir, _ => new State());
        var interval = TimeSpan.FromHours(options.IntervalHours);
        var now = _time.GetUtcNow();
        lock (state.Lock)
        {
            // Another working tree of the same repository is fetching it right now.
            if (state.Running)
            {
                return false;
            }

            if (forced is not null)
            {
                // Already tried for this refresh (a linked worktree of a repository just fetched).
                if (state.LastAttempt is { } attempted && attempted >= forced.Since)
                {
                    return false;
                }
            }
            else if (!IsDue(state, LastFetch(commonDir), interval, now))
            {
                return false;
            }

            state.Running = true;
            state.LastAttempt = now;
        }

        GitResult result;
        try
        {
            result = await _git.FetchAsync(repoPath, TimeSpan.FromSeconds(options.TimeoutSeconds), ct).ConfigureAwait(false);
        }
        catch
        {
            lock (state.Lock)
            {
                state.Running = false;
            }

            throw;
        }

        if (result.Ok)
        {
            lock (state.Lock)
            {
                state.Running = false;
                state.LastSuccess = _time.GetUtcNow();
                state.Failures = 0;
                state.LastError = null;
                state.Problem = null;
            }

            forced?.Succeeded();
            _logger.LogDebug("Fetched {Path}", repoPath);
            return true;
        }

        // git repeats the remote's URL, token and all, in its errors; this text goes to the hub.
        var error = Describe(result);
        var problem = Classify(result);
        int failures;
        lock (state.Lock)
        {
            state.Running = false;
            state.Failures++;
            state.LastError = error;
            state.Problem = problem;
            failures = state.Failures;
        }

        _logger.LogWarning("git fetch failed in {Path} ({Problem}, {Failures} in a row; next try in {Minutes} min): {Error}",
            repoPath, problem, failures, (int)Backoff(failures, interval).TotalMinutes, error);
        forced?.Failures.Enqueue($"{repoPath}: {error}");
        return false;
    }

    /// <summary>
    /// Due when the last failure's backoff has run out, or, while fetching works, when the newest of the agent's
    /// last fetch and FETCH_HEAD (a fetch made by hand counts too) is older than the interval.
    /// </summary>
    private static bool IsDue(State state, DateTimeOffset? fetchHead, TimeSpan interval, DateTimeOffset now)
    {
        if (state.Failures > 0)
        {
            return state.LastAttempt is not { } attempted || now - attempted >= Backoff(state.Failures, interval);
        }

        var last = Newest(state.LastSuccess, fetchHead);
        return last is null || now - last >= interval;
    }

    /// <summary>
    /// How fetching this repository is going, for the snapshot. Null when auto-fetch is off or the repository has
    /// no remote. Before the agent's first attempt, only FETCH_HEAD's time is known.
    /// </summary>
    public FetchHealth? Health(string commonDir, bool hasRemotes)
    {
        var options = _options.CurrentValue.AutoFetch;
        if (!options.Enabled || !hasRemotes)
        {
            return null;
        }

        var interval = TimeSpan.FromHours(options.IntervalHours);
        var fetchHead = LastFetch(commonDir);
        if (!_states.TryGetValue(commonDir, out var state))
        {
            return new FetchHealth { LastSuccessAt = fetchHead, NextAttemptAt = fetchHead is { } head ? head + interval : null };
        }

        lock (state.Lock)
        {
            var success = Newest(state.LastSuccess, fetchHead);
            return new FetchHealth
            {
                LastSuccessAt = success,
                LastAttemptAt = state.LastAttempt,
                LastError = state.Failures > 0 ? state.LastError : null,
                Problem = state.Failures > 0 ? state.Problem : null,
                Failures = state.Failures,
                NextAttemptAt = state.Failures > 0
                    ? state.LastAttempt + Backoff(state.Failures, interval)
                    : success + interval,
            };
        }
    }

    /// <summary>What went wrong, in a line or two of git's own words, credentials removed. Never empty.</summary>
    internal static string Describe(GitResult result)
    {
        var text = RemoteUrlNormalizer.RedactCredentials(result.StdErr.Trim());
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => !l.StartsWith("hint:", StringComparison.OrdinalIgnoreCase))
            .ToList();
        // "fatal: Could not read from remote repository." after the real reason says nothing new.
        var useful = lines.Where(l => !l.Contains("Could not read from remote repository", StringComparison.OrdinalIgnoreCase)
            && !l.StartsWith("Please make sure you have the correct access rights", StringComparison.OrdinalIgnoreCase)
            && !l.Equals("and the repository exists.", StringComparison.OrdinalIgnoreCase)).ToList();
        var message = string.Join(" ", (useful.Count > 0 ? useful : lines).Take(2));
        if (message.Length == 0)
        {
            message = result.TimedOut ? "git fetch timed out" : $"git fetch exited with {result.ExitCode}";
        }

        return message.Length > MaxErrorLength ? message[..MaxErrorLength] + "…" : message;
    }

    /// <summary>The kind of failure, from git's message: one of <see cref="FetchProblems"/>.</summary>
    internal static string Classify(GitResult result)
    {
        if (result.TimedOut)
        {
            return FetchProblems.TimedOut;
        }

        var text = result.StdErr;
        bool Has(params string[] parts) => parts.Any(p => text.Contains(p, StringComparison.OrdinalIgnoreCase));

        if (Has("was not run: this repository's own config"))
        {
            return FetchProblems.Refused;
        }

        if (Has("Could not resolve host", "Network is unreachable", "No route to host", "Connection timed out", "Operation timed out",
                "Connection refused", "Could not connect", "Temporary failure in name resolution", "nodename nor servname", "Failed to connect",
                "Connection reset", "ssh: connect to host"))
        {
            return FetchProblems.Offline;
        }

        if (Has("Repository not found", "does not appear to be a git repository", "does not exist", "not found", "error: 404", "returned error: 404"))
        {
            return FetchProblems.RemoteGone;
        }

        if (Has("Authentication failed", "Permission denied", "could not read Username", "could not read Password", "terminal prompts disabled",
                "Invalid username or password", "returned error: 401", "returned error: 403", "error: 401", "error: 403", "Host key verification failed",
                "bad credentials", "token", "SSO", "credential"))
        {
            return FetchProblems.Authentication;
        }

        return FetchProblems.Other;
    }

    private static DateTimeOffset? Newest(DateTimeOffset? a, DateTimeOffset? b) =>
        a is null ? b : b is null ? a : a > b ? a : b;

    /// <summary>
    /// When a fetch last brought anything, from FETCH_HEAD: its time when it lists something. git empties the file
    /// at the start of every fetch, so a fetch that failed leaves it empty, with a new time; before 0.9.0 that
    /// time was taken for a fetch that worked, and the failed fetch was not tried again for the whole interval.
    /// </summary>
    public static DateTimeOffset? LastFetch(string commonDir)
    {
        try
        {
            var file = new FileInfo(Path.Combine(commonDir, "FETCH_HEAD"));
            return file.Exists && file.Length > 0 ? new DateTimeOffset(file.LastWriteTimeUtc, TimeSpan.Zero) : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }
}
