using System.Globalization;
using DevDash.Agent.Git;
using DevDash.Contracts;
using DevDash.Core.Git;
using Microsoft.Extensions.Options;

namespace DevDash.Agent.Scanning;

/// <summary>Collects the git state of one working tree using read-only git commands.</summary>
public sealed class RepoScanner
{
    private const char Sep = '\u001f';
    private const int MaxStatPaths = 2000;

    /// <summary>The scan's one <c>git status</c>, with nothing left to the user's or the repository's config.</summary>
    internal static readonly string[] StatusArgs = ["status", "--porcelain=v2", "--branch", "--ignored=traditional", "--untracked-files=normal", "--ignore-submodules=none"];

    private readonly GitRunner _git;
    private readonly FetchService _fetch;
    private readonly IOptionsMonitor<AgentOptions> _options;
    private readonly CommitGraphCollector _graphs;
    private readonly SafetyCollector _safety;
    private readonly ActivityCollector _activity;
    private readonly SquashDetector _squash;

    public RepoScanner(GitRunner git, FetchService fetch, IOptionsMonitor<AgentOptions> options, TimeProvider? time = null)
    {
        _activity = new ActivityCollector(git, time);
        _git = git;
        _graphs = new CommitGraphCollector(git);
        _squash = new SquashDetector(git);
        _safety = new SafetyCollector(git, options);
        _fetch = fetch;
        _options = options;
    }

    /// <summary>Returns the git state, or throws <see cref="GitScanException"/> when the folder cannot be read as a repo.</summary>
    /// <param name="justFetched">The caller has fetched this repository itself a moment ago: do not fetch, and compare tags with the remote now.</param>
    public async Task<GitState> ScanAsync(string path, bool allowFetch, CancellationToken ct, ForcedFetch? forcedFetch = null, bool justFetched = false)
    {
        var timeout = TimeSpan.FromSeconds(_options.CurrentValue.GitTimeoutSeconds);
        Task<GitResult> Run(params string[] args) => _git.RunAsync(path, args, timeout, ct);

        var dirs = await Run("rev-parse", "--path-format=absolute", "--git-common-dir", "--git-dir").ConfigureAwait(false);
        if (!dirs.Ok)
        {
            throw new GitScanException(dirs.StdErr.Trim());
        }

        var dirLines = dirs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var commonDir = dirLines.Length > 0 ? dirLines[0] : Path.Combine(path, ".git");
        var gitDir = dirLines.Length > 1 ? dirLines[1] : commonDir;

        var remotes = RemoteListParser.Parse(Required(await Run("remote", "-v").ConfigureAwait(false), "the remotes"));

        var fetched = justFetched;
        if (allowFetch && !justFetched)
        {
            fetched = await _fetch.FetchIfDueAsync(path, commonDir, remotes.Count > 0, ct, forcedFetch).ConfigureAwait(false);
        }

        // --ignored adds the ignored files to the same call; the safety facts are read from them. Every flag
        // that config can change is given: status.showUntrackedFiles=no (user or repository config) would
        // otherwise hide untracked and ignored files alike, and diff.ignoreSubmodules a submodule's changes.
        var statusResult = await Run(StatusArgs).ConfigureAwait(false);
        if (!statusResult.Ok)
        {
            throw new GitScanException(statusResult.StdErr.Trim());
        }

        var status = StatusParser.Parse(statusResult.StdOut);

        CommitInfo? lastCommit = null;
        var log = await Run("log", "-1", "--format=%H%x1f%cI%x1f%an%x1f%s").ConfigureAwait(false);
        if (log.Ok)
        {
            var f = log.StdOut.Trim().Split(Sep, 4);
            if (f.Length == 4 && DateTimeOffset.TryParse(f[1], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            {
                lastCommit = new CommitInfo { Sha = f[0], Date = date, Author = f[2], Subject = f[3] };
            }
        }

        var branches = ForEachRefParser.Parse(
            Required(await Run("for-each-ref", "--format=" + ForEachRefParser.Format, "refs/heads").ConfigureAwait(false), "the branches"));

        // Default branch: what origin/HEAD points at, else a conventional local name.
        string? defaultBranch = null;
        string? mergeTarget = null;
        var originHead = await Run("symbolic-ref", "--short", "refs/remotes/origin/HEAD").ConfigureAwait(false);
        // origin/HEAD is the repository's to set, to anything: a target such as refs/heads/--output=x would
        // come back from --short as an option. Such a name is ignored, and names are passed as option values.
        if (originHead.Ok && originHead.StdOut.Trim() is { Length: > 0 } remoteHead && !remoteHead.StartsWith('-'))
        {
            mergeTarget = remoteHead;
            var slash = remoteHead.IndexOf('/');
            defaultBranch = slash >= 0 ? remoteHead[(slash + 1)..] : remoteHead;
        }
        else
        {
            defaultBranch = new[] { "main", "master", "develop", "trunk" }
                .FirstOrDefault(name => branches.Any(b => b.Name == name));
            mergeTarget = defaultBranch;
        }

        if (mergeTarget is not null)
        {
            var merged = await Run("for-each-ref", "--merged=" + mergeTarget, "--format=%(refname:short)", "refs/heads").ConfigureAwait(false);
            if (merged.Ok)
            {
                var names = ForEachRefParser.ParseNames(merged.StdOut);
                branches = branches.Select(b => b with { MergedIntoDefault = names.Contains(b.Name) }).ToList();
            }
        }

        // The branch map may be drawn along another line than the default branch (develop, in git-flow).
        // "Merged" on the map then means merged into that line; cleanup keeps asking about the default branch.
        var graphTrunk = await GraphTrunkAsync(args => Run(args), mergeTarget, defaultBranch).ConfigureAwait(false);
        if (graphTrunk is not null && graphTrunk != mergeTarget)
        {
            var merged = await Run("for-each-ref", "--merged=" + graphTrunk, "--format=%(refname:short)", "refs/heads").ConfigureAwait(false);
            if (merged.Ok)
            {
                var names = ForEachRefParser.ParseNames(merged.StdOut);
                branches = branches.Select(b => b with { MergedIntoTrunk = names.Contains(b.Name) }).ToList();
            }
        }

        // Which branches are on a remote, local-only tags, ignored and secret-looking files, submodules.
        var (safety, checkedBranches) = await _safety.CollectAsync(
            path,
            new SafetyRequest
            {
                CommonDir = commonDir,
                GitDir = gitDir,
                Status = status,
                Branches = branches,
                Remotes = remotes,
                MayAskRemote = justFetched || (allowFetch && _options.CurrentValue.AutoFetch.Enabled),
                Fetched = fetched,
            },
            timeout,
            ct).ConfigureAwait(false);
        branches = checkedBranches;

        // Branches whose unpushed commits are on the trunk under other names (squash merged, rebased).
        branches = await _squash.DetectAsync(path, graphTrunk, branches, timeout, ct).ConfigureAwait(false);

        var worktrees = WorktreeListParser.Parse(Required(await Run("worktree", "list", "--porcelain").ConfigureAwait(false), "the worktrees"));

        // T3 Code's own worktrees (~/.t3/worktrees/…) are reported here, on the repository they belong to, and marked as T3's.
        worktrees = T3Code.T3Locator.MarkOwned(worktrees, _options.CurrentValue.T3.WorktreesFolder());
        var stashes = StashListParser.Parse(Required(await Run("stash", "list", "--format=" + StashListParser.Format).ConfigureAwait(false), "the stashes"));

        // The commit each stash was made on, so the branch map can pin it to a commit.
        if (stashes.Count > 0)
        {
            var bases = await Run("stash", "list", "--format=%H%x1f%P").ConfigureAwait(false);
            if (bases.Ok)
            {
                var baseOf = new Dictionary<string, string>(StringComparer.Ordinal);
                foreach (var line in bases.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
                {
                    var f = line.TrimEnd('\r').Split(Sep);
                    if (f.Length == 2 && f[1].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [var first, ..])
                    {
                        baseOf[f[0]] = first;
                    }
                }

                stashes = stashes.Select(s => s.Sha is not null && baseOf.TryGetValue(s.Sha, out var b) ? s with { BaseSha = b } : s).ToList();
            }
        }

        var isLinked = !PathsEqual(commonDir, gitDir);
        // Linked worktrees get the repository's graph too (it is cached, so that costs one for-each-ref);
        // MachineScanner drops the copies when the main working tree is in the same snapshot.
        var graph = await _graphs.CollectAsync(
            path,
            commonDir,
            new GraphRequest
            {
                Branches = branches,
                TrunkRef = graphTrunk,
                ExtraTips =
                [
                    .. worktrees.Where(w => !w.Prunable && w.Head is not null).Select(w => w.Head!),
                    .. stashes.Where(s => s.BaseSha is not null).Select(s => s.BaseSha!),
                ],
                HasRemotes = remotes.Count > 0,
                SquashMergedTips = branches.Where(b => b.SquashMergedInto is not null).Select(b => b.Sha).ToList(),
            },
            timeout,
            ct).ConfigureAwait(false);

        // Commits per day for the heatmap. Cached against the refs, like the graph.
        var activity = _options.CurrentValue.Activity
            ? await _activity.CollectAsync(path, commonDir, timeout, ct).ConfigureAwait(false)
            : null;

        var (trackedAt, untrackedAt, recent) = NewestChange(path, status.Paths);
        var remoteBranches = remotes.Count == 0 ? [] : await RemoteBranchesAsync(args => Run(args), remotes).ConfigureAwait(false);

        return new GitState
        {
            Branch = status.Branch,
            Detached = status.Detached,
            HeadSha = status.HeadSha,
            Upstream = status.Upstream,
            UpstreamGone = status.UpstreamGone,
            Ahead = status.Ahead,
            Behind = status.Behind,
            Staged = status.Staged,
            Unstaged = status.Unstaged,
            Untracked = status.Untracked,
            Conflicted = status.Conflicted,
            NewestTrackedChangeAt = trackedAt,
            NewestUntrackedAt = untrackedAt,
            RecentChanges = recent,
            LastCommit = lastCommit,
            DefaultBranch = defaultBranch,
            IsLinkedWorktree = isLinked,
            CommonDir = commonDir,
            MainWorktreePath = isLinked && worktrees.Count > 0 ? worktrees[0].Path : null,
            LastFetchAt = FetchService.LastFetch(commonDir),
            Remotes = remotes,
            Branches = branches,
            Worktrees = worktrees,
            Stashes = stashes,
            Graph = graph,
            Safety = safety,
            Activity = activity,
            RemoteBranches = remoteBranches,
            InProgress = GitOps.InProgressCollector.Collect(gitDir), // §31: a merge, rebase, cherry-pick or bisect left in progress; a leftover index.lock
        };
    }

    /// <summary>
    /// Every remote-tracking branch but <c>*/HEAD</c>, newest commit first, capped at
    /// <see cref="RemoteBranchInfo.MaxCount"/>. One <c>for-each-ref</c>.
    /// </summary>
    internal static async Task<IReadOnlyList<RemoteBranchInfo>> RemoteBranchesAsync(Func<string[], Task<GitResult>> run, IReadOnlyList<RemoteInfo> remotes)
    {
        var listed = await run(["for-each-ref", "--sort=-committerdate", "--format=%(objectname)%1f%(refname)%1f%(committerdate:iso-strict)%1f%(symref)", "refs/remotes"]).ConfigureAwait(false);
        if (!listed.Ok)
        {
            return [];
        }

        const string prefix = "refs/remotes/";
        var names = remotes.Select(r => r.Name).Distinct(StringComparer.Ordinal).OrderByDescending(n => n.Length).ToList();
        var result = new List<RemoteBranchInfo>();
        foreach (var line in listed.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = line.TrimEnd('\r').Split(Sep);
            if (f.Length != 4 || !CommitLogParser.IsSha(f[0]) || !f[1].StartsWith(prefix, StringComparison.Ordinal) || f[3].Length > 0 || f[1].EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            var name = f[1][prefix.Length..];
            result.Add(new RemoteBranchInfo
            {
                Name = name,
                Remote = names.FirstOrDefault(r => name.StartsWith(r + "/", StringComparison.Ordinal)),
                Sha = f[0],
                Date = DateTimeOffset.TryParse(f[2], CultureInfo.InvariantCulture, DateTimeStyles.None, out var date) ? date : null,
            });
            if (result.Count == RemoteBranchInfo.MaxCount)
            {
                break;
            }
        }

        return result;
    }


    /// <summary>
    /// The newest mtime of the changed tracked and untracked paths, and the few most recently written
    /// paths (names only, for "Where I left off"). A deleted file has no mtime and is left out.
    /// </summary>
    internal static (DateTimeOffset? Tracked, DateTimeOffset? Untracked, IReadOnlyList<RecentChange>? Recent) NewestChange(string repo, IReadOnlyList<ChangedPath> paths)
    {
        DateTimeOffset? tracked = null, untracked = null;
        var seen = new List<RecentChange>();
        foreach (var changed in paths.Take(MaxStatPaths))
        {
            DateTime time;
            try
            {
                var full = Path.Combine(repo, changed.Path.TrimEnd('/'));
                if (File.Exists(full))
                {
                    time = File.GetLastWriteTimeUtc(full);
                }
                else if (Directory.Exists(full))
                {
                    time = Directory.GetLastWriteTimeUtc(full);
                }
                else
                {
                    continue; // deleted file
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
            {
                continue;
            }

            var value = new DateTimeOffset(time, TimeSpan.Zero);
            if (changed.Tracked)
            {
                tracked = tracked is null || value > tracked ? value : tracked;
            }
            else
            {
                untracked = untracked is null || value > untracked ? value : untracked;
            }

            seen.Add(new RecentChange { Path = changed.Path, ModifiedAt = value, Untracked = changed.Tracked ? null : true });
        }

        IReadOnlyList<RecentChange>? recent = seen.Count == 0
            ? null
            : seen.OrderByDescending(c => c.ModifiedAt).ThenBy(c => c.Path, StringComparer.Ordinal).Take(RecentChange.MaxPerRepo).ToList();
        return (tracked, untracked, recent);
    }

    /// <summary>
    /// The line the branch map is drawn along. Usually the default branch, but in a git-flow repository
    /// (default <c>main</c>, day-to-day work merged into <c>develop</c>) that would put all of develop
    /// "off the main line". So when a develop branch exists and has newer commits than the default
    /// branch, it is the map's trunk instead. "Merged into default" for cleanup is not affected.
    /// </summary>
    internal static async Task<string?> GraphTrunkAsync(Func<string[], Task<GitResult>> run, string? mergeTarget, string? defaultBranch)
    {
        if (mergeTarget is null || defaultBranch is "develop" or "development")
        {
            return mergeTarget;
        }

        var slash = mergeTarget.IndexOf('/');
        var remote = mergeTarget == defaultBranch || slash < 0 ? null : mergeTarget[..slash];
        foreach (var name in (string[])["develop", "development"])
        {
            var candidate = remote is null ? name : $"{remote}/{name}";
            var refName = remote is null ? $"refs/heads/{name}" : $"refs/remotes/{candidate}";
            if (!(await run(["rev-parse", "--verify", "--quiet", refName]).ConfigureAwait(false)).Ok)
            {
                continue;
            }

            var mine = await TipTimeAsync(run, candidate).ConfigureAwait(false);
            var theirs = await TipTimeAsync(run, mergeTarget).ConfigureAwait(false);
            return mine is { } m && theirs is { } t && m > t ? candidate : mergeTarget;
        }

        return mergeTarget;
    }

    private static async Task<long?> TipTimeAsync(Func<string[], Task<GitResult>> run, string rev)
    {
        // The name comes from the repository (origin/HEAD): never let it be read as an option.
        var result = await run(["log", "-1", "--format=%ct", "--end-of-options", rev]).ConfigureAwait(false);
        return result.Ok && long.TryParse(result.StdOut.Trim(), out var t) ? t : null;
    }

    /// <summary>
    /// The output of a call the safety verdict depends on. A failed or timed-out one is not "no branches" or
    /// "no stashes": it is unknown, so the scan of this repository fails and the last good state is kept, stale.
    /// </summary>
    internal static string Required(GitResult result, string what) =>
        result.Ok ? result.StdOut : throw new GitScanException($"could not list {what}: {(result.TimedOut ? "git timed out" : result.StdErr.Trim())}");

    private static bool PathsEqual(string a, string b) =>
        string.Equals(a.TrimEnd('/', '\\'), b.TrimEnd('/', '\\'), OperatingSystem.IsLinux() ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase);
}

public sealed class GitScanException(string message) : Exception(message);
