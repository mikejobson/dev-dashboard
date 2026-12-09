using System.Collections.Concurrent;
using DevDash.Contracts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DevDash.Agent.Scanning;

public enum SizeMode
{
    /// <summary>Use cached sizes only; never walk build folders.</summary>
    CachedOnly,

    /// <summary>Measure entries whose cached size is missing or older than the size-scan interval.</summary>
    WhenDue,

    /// <summary>Measure everything now.</summary>
    Force,
}

/// <param name="ForcedFetch">Set for a refresh asked for from the dashboard: fetch now instead of when due. Needs <paramref name="AllowFetch"/>.</param>
public sealed record ScanRequest(bool AllowFetch, SizeMode Sizes, Git.ForcedFetch? ForcedFetch = null)
{
    /// <summary>
    /// Set by an action that has just fetched the repository itself: the scan does not fetch again, and
    /// lists the remote's tags afresh whatever the auto-fetch setting, so the result is as current as it can be.
    /// </summary>
    public bool JustFetched { get; init; }
}

/// <summary>Scans the configured roots into a <see cref="MachineSnapshot"/>. Reads only, apart from optional fetches.</summary>
public sealed class MachineScanner
{
    private readonly RepoScanner _repos;
    private readonly SizeCache _sizes;
    private readonly IOptionsMonitor<AgentOptions> _options;
    private readonly ILogger<MachineScanner> _logger;
    private readonly TimeProvider _time;
    private readonly Toolchains.ToolchainService? _toolchains;
    private readonly Dependencies.DependencyCache? _dependencies;
    private readonly Dependencies.DependencyTargets? _dependencyTargets;
    private readonly T3Code.T3Service? _t3;
    private readonly Disk.DiskService? _disk;
    private readonly DevServers.DevServerCollector? _devServers;

    /// <summary>
    /// The last git state each repository was read with, and when. When a later scan cannot read it (git timed out
    /// on a busy machine, say), the snapshot carries this, flagged stale, rather than a plain folder: its branches
    /// and safety facts do not vanish from the dashboard for one scan, and nothing destructive is offered from it.
    /// </summary>
    private readonly ConcurrentDictionary<string, (DevEntry Entry, DateTimeOffset At)> _lastGood = new(StringComparer.Ordinal);

    /// <summary>
    /// The machine facts read afresh with every push (§21): the last disk report (measured in the background, only read
    /// here) and the listening dev servers, matched to the working trees in <paramref name="entries"/>. Never fails a scan.
    /// </summary>
    public async Task<MachineInfo> WithMachineFactsAsync(MachineInfo machine, IReadOnlyList<DevEntry> entries, CancellationToken ct)
    {
        DevServerReport? servers = null;
        if (_devServers is not null)
        {
            try
            {
                servers = await _devServers.CollectAsync(entries, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning("Could not list dev servers: {Error}", ex.Message);
            }
        }

        return machine with { Disk = _disk?.Current, DevServers = servers };
    }

    public MachineScanner(
        RepoScanner repos, SizeCache sizes, IOptionsMonitor<AgentOptions> options, ILogger<MachineScanner> logger, TimeProvider? time = null,
        Toolchains.ToolchainService? toolchains = null, Dependencies.DependencyCache? dependencies = null, Dependencies.DependencyTargets? dependencyTargets = null,
        T3Code.T3Service? t3 = null, Disk.DiskService? disk = null, DevServers.DevServerCollector? devServers = null)
    {
        _disk = disk;
        _devServers = devServers;
        _t3 = t3;
        _toolchains = toolchains;
        _dependencies = dependencies;
        _dependencyTargets = dependencyTargets;
        _repos = repos;
        _sizes = sizes;
        _options = options;
        _logger = logger;
        _time = time ?? TimeProvider.System;
    }

    public async Task<MachineSnapshot> ScanAsync(ScanRequest request, CancellationToken ct)
    {
        var options = _options.CurrentValue;
        var cost = ScanCost.Begin(_time);
        var started = _time.GetTimestamp();
        var scannedAt = _time.GetUtcNow();
        var roots = options.ResolveRoots();
        var machine = await MachineInfoProvider.GetAsync(options, ct).ConfigureAwait(false);
        if (_toolchains is not null)
        {
            // Collected for the first scan after the agent starts, then reused for hours: not a cost of every scan.
            using (ScanCost.Start("toolchains"))
            {
                machine = machine with { Toolchains = await _toolchains.GetAsync(ct).ConfigureAwait(false) };
            }
        }

        var targets = new List<(string Root, string Path)>();
        foreach (var root in roots)
        {
            if (!Directory.Exists(root))
            {
                _logger.LogWarning("Scan root {Root} does not exist", root);
                continue;
            }

            targets.AddRange(TopLevel(root).Select(path => (root, path)));
        }

        var found = new DevEntry?[targets.Count];
        var timedOut = new ConcurrentQueue<int>();
        await Parallel.ForEachAsync(
            Enumerable.Range(0, targets.Count),
            new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, options.MaxParallelism), CancellationToken = ct },
            async (i, token) =>
            {
                (found[i], var slow) = await ScanTopLevelAsync(targets[i].Root, targets[i].Path, request, options.WorktreeContainerDepth, token).ConfigureAwait(false);
                if (slow)
                {
                    timedOut.Enqueue(i);
                }
            })
            .ConfigureAwait(false);

        // A git call that timed out while several entries were scanned at once is most often the machine being busy,
        // not the repository: each such entry is scanned once more, on its own, before it is reported stale or unclear.
        var retried = 0;
        foreach (var i in timedOut.Order())
        {
            retried++;
            _logger.LogInformation("Scanning {Path} again on its own: git timed out while {Count} entries were scanned at once", targets[i].Path, options.MaxParallelism);
            (found[i], _) = await ScanTopLevelAsync(targets[i].Root, targets[i].Path, request with { ForcedFetch = null }, options.WorktreeContainerDepth, ct).ConfigureAwait(false);
        }

        var entries = found.Where(e => e is not null).Select(e => e!).ToArray();

        if (request.Sizes != SizeMode.CachedOnly)
        {
            _sizes.Save();
        }

        // The background dependency checks work through whatever the latest full scan found.
        _dependencyTargets?.Offer(DevDash.Core.RepoIdentity.Flatten(entries).Where(e => e.Kind == EntryKind.GitRepo).Select(e => e.Path));

        // T3 Code: each repository's own project and threads. Read-only calls; a T3 that is missing or not running only leaves them out.
        IReadOnlyList<DevEntry> scanned = entries;
        if (_t3 is not null && await _t3.InfoAsync(ct).ConfigureAwait(false) is { } t3Info)
        {
            using (ScanCost.Start("t3 threads"))
            {
                scanned = await _t3.EnrichAsync(scanned, fullScan: true, ct).ConfigureAwait(false);
            }

            machine = machine with { T3 = _t3.Current ?? t3Info, AcceptsT3 = options.Actions.Enabled && t3Info.Available, AcceptsStartT3Thread = options.T3.AllowStartFromHub };
        }

        using (ScanCost.Start("dev servers"))
        {
            machine = await WithMachineFactsAsync(machine, scanned, ct).ConfigureAwait(false);
        }

        var duration = _time.GetElapsedTime(started);
        var (lastError, lastErrorAt) = LastError;
        if (_logger.IsEnabled(LogLevel.Debug))
        {
            foreach (var command in cost.Commands())
            {
                _logger.LogDebug("Scan cost: {Name} ×{Calls}, {Total} ms in all, slowest {Max} ms, {TimedOut} timed out", command.Name, command.Calls, command.TotalMs, command.MaxMs, command.TimedOut);
            }
        }

        return new MachineSnapshot
        {
            Machine = machine,
            ScannedAt = _time.GetUtcNow(),
            ScanDurationMs = (long)duration.TotalMilliseconds,
            Roots = roots,
            Entries = WithOneGraphPerRepository(scanned.OrderBy(e => e.Root, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList()),
            Health = cost.Summarise(scannedAt, duration, Math.Max(1, options.MaxParallelism), retried, lastError, lastErrorAt),
        };
    }

    private readonly Lock _errorLock = new();
    private (string? Message, DateTimeOffset? At) _lastError;

    /// <summary>The last full scan that failed outright, and when. Reported in every snapshot's <see cref="ScanHealth"/> from then on.</summary>
    public (string? Message, DateTimeOffset? At) LastError
    {
        get
        {
            lock (_errorLock)
            {
                return _lastError;
            }
        }
    }

    /// <summary>
    /// Notes that a full scan failed outright, and returns the last snapshot with that in its health, to push so the
    /// dashboard says so rather than just going stale. Its entries and scan time are left as they were.
    /// </summary>
    public MachineSnapshot? RecordFailure(string message, MachineSnapshot? last)
    {
        var at = _time.GetUtcNow();
        var text = message.Length > 300 ? message[..300] + "…" : message;
        lock (_errorLock)
        {
            _lastError = (text, at);
        }

        return last is null ? null : last with { Health = (last.Health ?? new ScanHealth()) with { LastError = text, LastErrorAt = at } };
    }

    /// <summary>
    /// One top-level entry of a full scan, timed: its own clock, and the git calls made for it. Also says whether a
    /// local git call timed out for it (a fetch or <c>ls-remote</c> that did is the network's doing, not the machine's).
    /// </summary>
    private async Task<(DevEntry? Entry, bool TimedOut)> ScanTopLevelAsync(string root, string path, ScanRequest request, int containerDepth, CancellationToken ct)
    {
        var cost = ScanCost.BeginEntry(path);
        var entry = await ScanEntrySafelyAsync(root, path, request, containerDepth, useLastGood: true, ct).ConfigureAwait(false);
        cost?.Stop();
        return (entry, cost is { LocalTimeouts: > 0 });
    }

    /// <summary>
    /// A repository and its linked worktrees share one commit graph. When the main working tree is in the
    /// snapshot it carries the graph and the linked worktrees' copies are dropped; a linked worktree whose
    /// main working tree is outside the scan roots keeps its own.
    /// </summary>
    public static IReadOnlyList<DevEntry> WithOneGraphPerRepository(IReadOnlyList<DevEntry> entries)
    {
        var carried = new HashSet<string>(StringComparer.Ordinal);
        var carriedActivity = new HashSet<string>(StringComparer.Ordinal);
        void Collect(IEnumerable<DevEntry> list)
        {
            foreach (var entry in list)
            {
                if (entry.Git is { IsLinkedWorktree: false, Graph: not null, CommonDir: { } dir })
                {
                    carried.Add(dir);
                }

                if (entry.Git is { IsLinkedWorktree: false, Activity: not null, CommonDir: { } activityDir })
                {
                    carriedActivity.Add(activityDir);
                }

                Collect(entry.Children);
            }
        }

        DevEntry Strip(DevEntry entry)
        {
            var children = entry.Children.Count == 0 ? entry.Children : entry.Children.Select(Strip).ToList();
            var git = entry.Git;
            if (git is { IsLinkedWorktree: true, Graph: not null, CommonDir: { } dir } && !carried.Add(dir))
            {
                // The remote branches are the repository's too, and go with the graph.
                git = git with { Graph = null, RemoteBranches = null };
            }

            // The same goes for the commits-per-day counts: one history, sent once.
            if (git is { IsLinkedWorktree: true, Activity: not null, CommonDir: { } shared } && !carriedActivity.Add(shared))
            {
                git = git with { Activity = null };
            }

            return ReferenceEquals(git, entry.Git) && ReferenceEquals(children, entry.Children) ? entry : entry with { Git = git, Children = children };
        }

        Collect(entries);
        return entries.Select(Strip).ToList();
    }

    /// <summary>Scans a single top-level entry (used for debounced rescans). Returns null when it no longer exists.</summary>
    /// <param name="enrichT3">False for a rescan after file changes: T3 Code is not asked again (the caller keeps what the last full scan found).</param>
    public async Task<DevEntry?> ScanEntryAsync(string root, string name, ScanRequest request, CancellationToken ct, bool enrichT3 = true)
    {
        var path = Path.Combine(root, name);
        if (!Directory.Exists(path) && !File.Exists(path))
        {
            return null;
        }

        var entry = await ScanEntrySafelyAsync(root, path, request, _options.CurrentValue.WorktreeContainerDepth, useLastGood: true, ct).ConfigureAwait(false);
        if (entry is null)
        {
            return null;
        }

        if (request.Sizes != SizeMode.CachedOnly)
        {
            _sizes.Save();
        }

        if (_t3 is not null && enrichT3)
        {
            entry = (await _t3.EnrichAsync([entry], fullScan: false, ct).ConfigureAwait(false))[0];
        }

        return entry;
    }

    /// <summary>
    /// Scans one folder as an entry of its own, wherever it sits under <paramref name="root"/>: a top-level
    /// repository, or a working tree inside a worktree folder. Used to look at a project once more
    /// before it is removed. It is not put into any snapshot, and never falls back to an earlier scan:
    /// what it returns is what the folder is now, or a folder with <see cref="DevEntry.Error"/> set.
    /// </summary>
    public Task<DevEntry> ScanRepoAsync(string root, string path, ScanRequest request, CancellationToken ct) =>
        ScanEntryAsync(root, path, request, containerDepth: 0, useLastGood: false, ct);

    /// <summary>
    /// One entry, whatever goes wrong in it: an exception scanning one folder (a manifest that is not what it
    /// should be, a file deleted half way through) costs that entry, never the whole snapshot. Null when the
    /// entry vanished while it was being read.
    /// </summary>
    private async Task<DevEntry?> ScanEntrySafelyAsync(string root, string path, ScanRequest request, int containerDepth, bool useLastGood, CancellationToken ct)
    {
        var started = _time.GetTimestamp();
        var entry = await ScanEntryCaughtAsync(root, path, request, containerDepth, useLastGood, ct).ConfigureAwait(false);
        return entry is null ? null : entry with { ScanMs = (long)_time.GetElapsedTime(started).TotalMilliseconds };
    }

    private async Task<DevEntry?> ScanEntryCaughtAsync(string root, string path, ScanRequest request, int containerDepth, bool useLastGood, CancellationToken ct)
    {
        try
        {
            return await ScanEntryAsync(root, path, request, containerDepth, useLastGood, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            if (!File.Exists(path) && !Directory.Exists(path))
            {
                return null;
            }

            _logger.LogWarning("Could not scan {Path}: {Error}", path, ex.Message);
            var error = $"Could not be scanned: {ex.Message}";
            if (useLastGood && Stale(path, error) is { } stale)
            {
                return stale;
            }

            return new DevEntry
            {
                Root = root,
                Name = Path.GetFileName(path),
                Path = path,
                Kind = File.Exists(path) ? EntryKind.LooseFile : EntryKind.NonGitFolder,
                Error = error,
            };
        }
    }

    /// <summary>The last good scan of a repository, marked as stale with why this one failed. Null when there is none.</summary>
    private DevEntry? Stale(string path, string error) =>
        _lastGood.TryGetValue(path, out var good) ? good.Entry with { Error = error, StaleSince = good.At } : null;

    private static IEnumerable<string> TopLevel(string dir)
    {
        try
        {
            return Directory.EnumerateFileSystemEntries(dir)
                .Where(p => !Path.GetFileName(p).StartsWith('.'))
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    private async Task<DevEntry> ScanEntryAsync(string root, string path, ScanRequest request, int containerDepth, bool useLastGood, CancellationToken ct)
    {
        var name = Path.GetFileName(path);
        if (File.Exists(path))
        {
            return new DevEntry
            {
                Root = root,
                Name = name,
                Path = path,
                Kind = EntryKind.LooseFile,
                LastModified = new DateTimeOffset(File.GetLastWriteTimeUtc(path), TimeSpan.Zero),
                Size = new SizeInfo { TotalBytes = new FileInfo(path).Length, MeasuredAt = _time.GetUtcNow() },
            };
        }

        var hasGit = Directory.Exists(Path.Combine(path, ".git")) || File.Exists(Path.Combine(path, ".git"));
        if (hasGit)
        {
            try
            {
                var git = await _repos.ScanAsync(path, request.AllowFetch, ct, request.ForcedFetch, request.JustFetched).ConfigureAwait(false);
                var stats = Walk(path, request);
                var entry = new DevEntry
                {
                    Root = root,
                    Name = name,
                    Path = path,
                    Kind = EntryKind.GitRepo,
                    Git = git,
                    Description = ReadDescription(path),
                    LastModified = stats.LastModified,
                    Size = stats.Size,
                    Pins = _options.CurrentValue.Toolchains.Enabled ? ReadPins(path) : null,
                    Dependencies = _options.CurrentValue.Dependencies.Enabled ? _dependencies?.HealthOf(path) : null,
                };
                _lastGood[path] = (entry, _time.GetUtcNow());
                return entry;
            }
            catch (GitScanException ex)
            {
                // A repository that was read before keeps that state, flagged stale. One that never was is sent
                // as a folder with the error: never as a plain folder that git "no longer knows about".
                _logger.LogWarning("Could not read {Path} as a git repo: {Error}", path, ex.Message);
                return (useLastGood ? Stale(path, ex.Message) : null) ?? Folder(root, path, request) with { Error = ex.Message };
            }
        }

        if (containerDepth > 0 && LooksLikeContainer(path))
        {
            var children = new List<DevEntry>();
            foreach (var child in TopLevel(path).Where(Directory.Exists))
            {
                if (await ScanEntrySafelyAsync(root, child, request, containerDepth - 1, useLastGood, ct).ConfigureAwait(false) is { } scanned)
                {
                    children.Add(scanned);
                }
            }

            DateTimeOffset?[] times = [.. children.Select(c => c.LastModified)];
            return new DevEntry
            {
                Root = root,
                Name = name,
                Path = path,
                Kind = EntryKind.WorktreeContainer,
                Children = children,
                Folder = Summarise(path),
                LastModified = times.Max() ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(path), TimeSpan.Zero),
            };
        }

        return Folder(root, path, request);
    }

    private DevEntry Folder(string root, string path, ScanRequest request)
    {
        var stats = Walk(path, request);
        return new DevEntry
        {
            Root = root,
            Name = Path.GetFileName(path),
            Path = path,
            Kind = EntryKind.NonGitFolder,
            Description = ReadDescription(path),
            Folder = Summarise(path),
            LastModified = stats.LastModified ?? new DateTimeOffset(Directory.GetLastWriteTimeUtc(path), TimeSpan.Zero),
            Size = stats.Size,
        };
    }

    private TreeStats Walk(string path, ScanRequest request)
    {
        var now = _time.GetUtcNow();
        var cached = _sizes.Get(path);
        var measure = request.Sizes switch
        {
            SizeMode.Force => true,
            SizeMode.WhenDue => cached is null || now - cached.MeasuredAt >= TimeSpan.FromHours(_options.CurrentValue.SizeScanIntervalHours),
            _ => false,
        };

        TreeStats stats;
        using (ScanCost.Start(measure ? "tree walk (sizes)" : "tree walk"))
        {
            stats = TreeWalker.Walk(path, measure, now);
        }

        if (stats.Size is not null)
        {
            _sizes.Set(path, stats.Size);
            return stats;
        }

        return stats with { Size = WithoutDeletedDirs(path, cached) };
    }

    private static DescriptionInputs? ReadDescription(string path)
    {
        using var _ = ScanCost.Start("readme and manifests");
        return DescriptionReader.Read(path);
    }

    private static IReadOnlyList<ToolchainPin>? ReadPins(string path)
    {
        using var _ = ScanCost.Start("toolchain pins");
        return Toolchains.PinReader.Read(path);
    }

    /// <summary>
    /// A cached size, less any build folder that has since been deleted (by hand, or by the finding's
    /// own <c>rm -rf</c>). Checking that a folder exists is cheap, unlike measuring it again, so a
    /// deletion shows on the next scan instead of when the size is next due.
    /// </summary>
    private SizeInfo? WithoutDeletedDirs(string path, SizeInfo? cached)
    {
        if (cached is null || cached.ReclaimableDirs.All(d => Directory.Exists(d.Path)))
        {
            return cached;
        }

        var kept = cached.ReclaimableDirs.Where(d => Directory.Exists(d.Path)).ToList();
        var removed = cached.ReclaimableBytes - kept.Sum(d => d.Bytes);
        var updated = cached with
        {
            ReclaimableDirs = kept,
            ReclaimableBytes = kept.Sum(d => d.Bytes),
            TotalBytes = Math.Max(0, cached.TotalBytes - removed),
        };
        _sizes.Set(path, updated);
        return updated;
    }

    /// <summary>
    /// A folder that is not a repo itself but holds working trees: named like <c>repo.worktrees</c>,
    /// or with at least one child that has a <c>.git</c> entry.
    /// </summary>
    private static bool LooksLikeContainer(string path)
    {
        if (DevDash.Core.RepoIdentity.IsWorktreeFolderName(Path.GetFileName(path)))
        {
            return true;
        }

        try
        {
            return Directory.EnumerateDirectories(path).Any(child =>
                Directory.Exists(Path.Combine(child, ".git")) || File.Exists(Path.Combine(child, ".git")));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static FolderSummary? Summarise(string path)
    {
        try
        {
            var files = Directory.EnumerateFiles(path).Select(Path.GetFileName).Where(n => n is not null && !n.StartsWith('.')).ToList();
            var dirs = Directory.EnumerateDirectories(path).Select(Path.GetFileName).Where(n => n is not null && !n.StartsWith('.')).ToList();
            return new FolderSummary
            {
                FileCount = files.Count,
                DirectoryCount = dirs.Count,
                SampleNames = files.Concat(dirs).OrderBy(n => n, StringComparer.OrdinalIgnoreCase).Take(8).Select(n => n!).ToList(),
            };
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
