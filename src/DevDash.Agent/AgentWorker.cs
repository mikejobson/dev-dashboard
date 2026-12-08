using System.Collections.Concurrent;
using DevDash.Agent.Scanning;
using DevDash.Contracts;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DevDash.Agent;

/// <summary>
/// The long-running service: a full scan on a timer, plus a debounced rescan of a single entry when
/// files under it change, and a refresh of a single entry when the dashboard asks for one. Every scan is
/// pushed to the hub. All of it happens on this one loop, so there is only ever one scan at a time and
/// one writer of the last snapshot.
/// </summary>
public sealed class AgentWorker : BackgroundService
{
    /// <summary>Folders whose changes never call for a rescan: build output, caches, tool state.</summary>
    private static readonly HashSet<string> IgnoredSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "node_modules", "bin", "obj", ".venv", "venv", "target", "dist", "build", "out", ".next", ".nuxt", ".svelte-kit", ".angular",
        ".turbo", ".parcel-cache", ".cache", "__pycache__", ".pytest_cache", ".mypy_cache", ".ruff_cache", ".tox", ".gradle",
        ".dart_tool", "DerivedData", "coverage", ".vs", ".idea",
    };

    /// <summary>
    /// Inside <c>.git</c>, the only changes that matter to the dashboard: what is checked out, what is staged,
    /// and local branches, tags and stashes. Not <c>refs/remotes</c> or <c>FETCH_HEAD</c>, which the agent's own
    /// fetch writes, and not objects, logs or locks, which every git command touches.
    /// </summary>
    internal static bool IsWatchedGitPath(IReadOnlyList<string> afterGit) => afterGit switch
    {
        ["HEAD"] or ["index"] or ["packed-refs"] => true,
        ["refs", "heads" or "tags", ..] => !afterGit[^1].EndsWith(".lock", StringComparison.Ordinal),
        ["refs", "stash"] => true,
        _ => false,
    };

    private readonly MachineScanner _scanner;
    private readonly HubClient _hub;
    private readonly IOptionsMonitor<AgentOptions> _options;
    private readonly ILogger<AgentWorker> _logger;
    private readonly PendingRescans _pending = new();
    private readonly SemaphoreSlim _signal = new(0);

    // Refreshes asked for from the dashboard, by entry. Kept apart from _pending: a full scan clears that,
    // and a refresh still has to happen (it forces sizes and a fetch) and be answered.
    private readonly Lock _refreshLock = new();
    private Dictionary<(string Root, string Name), List<TaskCompletionSource<Actions.RefreshOutcome>>> _refreshes = [];
    private readonly Updates.UpdateGuard? _guard;
    private readonly Actions.KnownRemotes? _knownRemotes;
    private MachineSnapshot? _last;
    private int _rescanNow;

    /// <summary>
    /// How often one entry may be rescanned because its files changed: at least a minute apart, backing off to
    /// five minutes while changes keep coming. Rescans asked for by an action or from the dashboard do not wait.
    /// </summary>
    public RescanThrottle Throttle { get; init; } = new(TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5));

    /// <summary>While a new version waits to be confirmed, it keeps trying to reach the hub this often.</summary>
    private static readonly TimeSpan VerifyRetry = TimeSpan.FromSeconds(30);

    public AgentWorker(MachineScanner scanner, HubClient hub, IOptionsMonitor<AgentOptions> options, ILogger<AgentWorker> logger, Actions.RescanRequests? rescans = null, Updates.UpdateGuard? guard = null, Actions.KnownRemotes? knownRemotes = null)
    {
        _guard = guard;
        _knownRemotes = knownRemotes;
        _scanner = scanner;
        _hub = hub;
        _options = options;
        _logger = logger;

        // An agent action just changed a repo: rescan its entry now, without the file-change debounce.
        if (rescans is not null)
        {
            rescans.Requested += (root, name) =>
            {
                _pending.Add((root, name), urgent: true);
                Volatile.Write(ref _rescanNow, 1);
                _signal.Release();
            };

            // A refresh from the dashboard: same loop, no debounce. Requests for one entry share one rescan.
            rescans.RefreshRequested += requests =>
            {
                lock (_refreshLock)
                {
                    foreach (var request in requests)
                    {
                        if (!_refreshes.TryGetValue((request.Root, request.Name), out var waiting))
                        {
                            _refreshes[(request.Root, request.Name)] = waiting = [];
                        }

                        waiting.Add(request.Completion);
                    }
                }

                Volatile.Write(ref _rescanNow, 1);
                _signal.Release();
            };

            // The disk report was measured again, or a cache was cleaned or a server stopped: push the machine's facts now.
            rescans.MachineChanged += () =>
            {
                Volatile.Write(ref _machineChanged, 1);
                Volatile.Write(ref _rescanNow, 1);
                _signal.Release();
            };
        }
    }

    private int _machineChanged;

    /// <summary>
    /// Runs the entry rescans that are waiting: file changes, and refreshes asked for from the dashboard.
    /// The service loop calls this between full scans; it must never run alongside one.
    /// </summary>
    public Task RescanPendingNowAsync(CancellationToken ct) => RescanPendingAsync(ct);

    /// <summary>One full scan and push, as the service loop does on its timer.</summary>
    public Task FullScanNowAsync(CancellationToken ct) => FullScanAndSettleAsync(quick: false, ct);

    /// <summary>
    /// A full scan, after which the rescans asked for before it started are done with. Those asked for while it
    /// ran stay: what it read of their entry may be from before the change (an action that just finished).
    /// </summary>
    private async Task FullScanAndSettleAsync(bool quick, CancellationToken ct)
    {
        var mark = _pending.Mark();
        await FullScanAsync(quick, ct).ConfigureAwait(false);
        _pending.SettleUpTo(mark);
        Throttle.Prune(DateTimeOffset.UtcNow);
    }

    /// <summary>The next moment a deferred file-change rescan may run. Null when nothing is waiting on the throttle.</summary>
    private DateTimeOffset? NextDeferred(DateTimeOffset now)
    {
        if (_last is null)
        {
            return null;
        }

        DateTimeOffset? earliest = null;
        foreach (var waiting in _pending.Waiting())
        {
            var at = waiting.Urgent ? now : Throttle.NotBefore((waiting.Root, waiting.Name)) ?? now;
            earliest = earliest is null || at < earliest ? at : earliest;
        }

        return earliest;
    }

    /// <summary>
    /// A version that has just updated itself proves it works by reaching the hub with its key. A hub from 0.8.4
    /// takes a hello for that, so the update is confirmed in seconds instead of after a full scan, which on a
    /// busy machine can outlast the verify window. An older hub only knows snapshots: then false.
    /// </summary>
    private async Task<bool> ConfirmWithHelloAsync(CancellationToken ct)
    {
        try
        {
            var machine = await MachineInfoProvider.GetAsync(_options.CurrentValue, ct).ConfigureAwait(false);
            if (!await _hub.HelloAsync(machine.MachineId, ct).ConfigureAwait(false))
            {
                return false;
            }

            if (_guard?.Confirm() is { } confirmed)
            {
                _logger.LogWarning("Update confirmed: devdash-agent {Version} has reported to the hub (was {Previous}). The previous version has been removed.",
                    confirmed.ToVersion, confirmed.FromVersion);
            }

            return true;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            _logger.LogWarning("Could not reach the hub to confirm the update: {Error}", ex.Message);
            return false;
        }
    }

    /// <summary>How long the loop waits after an error nothing else caught, so a persistent one cannot spin.</summary>
    internal static TimeSpan LoopErrorPause { get; set; } = TimeSpan.FromSeconds(30);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var options = _options.CurrentValue;
        _logger.LogInformation("devdash-agent {Version} scanning {Roots} every {Minutes} min, pushing to {Hub} (auto-fetch {Fetch})",
            MachineInfoProvider.AgentVersion, string.Join(", ", options.ResolveRoots()), options.ScanIntervalMinutes, options.HubUrl,
            options.AutoFetch.Enabled ? $"every {options.AutoFetch.IntervalHours}h" : "off");

        var watchers = options.Watch ? StartWatchers(options.ResolveRoots()) : [];
        try
        {
            var nextFull = DateTimeOffset.MinValue;
            while (!stoppingToken.IsCancellationRequested)
            {
                try
                {
                    if (DateTimeOffset.UtcNow >= nextFull)
                    {
                        // Just updated: reaching the hub is what confirms the new version. A hello does that at once;
                        // an older hub needs a snapshot, so get one there quickly (no fetching, no size scan) and keep
                        // trying until it lands. The normal scan follows straight after.
                        var verifying = _guard?.IsVerifying == true && !await ConfirmWithHelloAsync(stoppingToken).ConfigureAwait(false);
                        await FullScanAndSettleAsync(verifying, stoppingToken).ConfigureAwait(false);
                        nextFull = verifying
                            ? DateTimeOffset.UtcNow + (_guard!.IsVerifying ? VerifyRetry : TimeSpan.Zero)
                            : DateTimeOffset.UtcNow.AddMinutes(Math.Max(1, _options.CurrentValue.ScanIntervalMinutes));
                    }

                    // Wake for the next full scan, a change, or an entry whose throttle has run out.
                    var wake = nextFull;
                    if (NextDeferred(DateTimeOffset.UtcNow) is { } deferred && deferred < wake)
                    {
                        wake = deferred;
                    }

                    var wait = wake - DateTimeOffset.UtcNow;
                    var signaled = wait > TimeSpan.Zero && await _signal.WaitAsync(wait, stoppingToken).ConfigureAwait(false);
                    if (signaled)
                    {
                        // Something changed: let the edits settle, then rescan just the entries involved.
                        if (Interlocked.Exchange(ref _rescanNow, 0) == 0)
                        {
                            await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, _options.CurrentValue.WatchDebounceSeconds)), stoppingToken).ConfigureAwait(false);
                            Volatile.Write(ref _rescanNow, 0);
                        }

                        while (_signal.CurrentCount > 0)
                        {
                            await _signal.WaitAsync(stoppingToken).ConfigureAwait(false);
                        }
                    }
                    else if (DateTimeOffset.UtcNow >= nextFull)
                    {
                        continue; // the full scan reads everything that is waiting
                    }

                    await RescanPendingAsync(stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
                {
                    // Nothing a single pass throws may end the loop: a BackgroundService that faults stops the whole
                    // agent, and on Windows the scheduled task then stays down until the next logon.
                    _logger.LogError(ex, "The scan loop hit an unexpected error; carrying on in {Seconds}s", (int)LoopErrorPause.TotalSeconds);
                    await Task.Delay(LoopErrorPause, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
        finally
        {
            foreach (var watcher in watchers)
            {
                watcher.Dispose();
            }
        }
    }

    private async Task FullScanAsync(bool quick, CancellationToken ct)
    {
        try
        {
            var request = quick ? new ScanRequest(AllowFetch: false, SizeMode.CachedOnly) : new ScanRequest(AllowFetch: true, SizeMode.WhenDue);
            var snapshot = await _scanner.ScanAsync(request, ct).ConfigureAwait(false);
            _last = snapshot;
            _knownRemotes?.Update(snapshot);
            await PushAsync(snapshot, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogError(ex, "Scan failed");

            // Say so on the dashboard, not just by going quiet: the last snapshot again, with this error in its health.
            if (_scanner.RecordFailure(ex.Message, _last) is { } reported)
            {
                _last = reported;
                await PushAsync(reported, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task RescanPendingAsync(CancellationToken ct)
    {
        Dictionary<(string Root, string Name), List<TaskCompletionSource<Actions.RefreshOutcome>>> refreshes;
        lock (_refreshLock)
        {
            refreshes = _refreshes;
            _refreshes = [];
        }

        // Whatever happens below, everyone waiting on a refresh gets an answer.
        void Answer((string Root, string Name) key, Actions.RefreshOutcome outcome)
        {
            foreach (var waiting in refreshes[key])
            {
                waiting.TrySetResult(outcome);
            }
        }

        try
        {
            if (_last is null)
            {
                foreach (var key in refreshes.Keys)
                {
                    Answer(key, new Actions.RefreshOutcome(false, "The agent has not completed its first scan yet. Try again in a moment."));
                }

                return;
            }

            // An entry that is being refreshed needs no second, lighter rescan for its file changes. One whose
            // files changed waits for its throttle; one an action changed goes now.
            var now = DateTimeOffset.UtcNow;
            var changed = new List<(string Root, string Name)>();
            var urgent = new HashSet<(string Root, string Name)>();
            foreach (var waiting in _pending.Waiting())
            {
                var key = (waiting.Root, waiting.Name);
                if (!refreshes.ContainsKey(key) && !waiting.Urgent && !Throttle.IsDue(key, now))
                {
                    continue; // stays waiting; the loop wakes when it may go
                }

                _pending.Taken(key, waiting.Sequence);
                if (!refreshes.ContainsKey(key))
                {
                    changed.Add(key);
                    if (waiting.Urgent)
                    {
                        urgent.Add(key);
                    }
                }
            }

            var machineChanged = Interlocked.Exchange(ref _machineChanged, 0) == 1;
            if (changed.Count == 0 && refreshes.Count == 0 && !machineChanged)
            {
                return;
            }

            foreach (var key in changed.Concat(refreshes.Keys))
            {
                Throttle.Scanned(key, now);
            }

            var before = _last.Entries.ToList();

            var entries = _last.Entries.ToList();
            void Replace((string Root, string Name) key, DevEntry? entry)
            {
                entries.RemoveAll(e => e.Root == key.Root && e.Name == key.Name);
                if (entry is not null)
                {
                    entries.Add(entry);
                }
            }

            // A file-change rescan reads git and the folder, nothing else: T3 Code's threads are carried over from the
            // last full scan, and the machine facts (dev servers, disk) are not read again for it.
            var differs = refreshes.Count > 0 || machineChanged;
            foreach (var key in changed)
            {
                var old = before.FirstOrDefault(e => e.Root == key.Root && e.Name == key.Name);
                var fresh = await _scanner.ScanEntryAsync(key.Root, key.Name, new ScanRequest(AllowFetch: false, SizeMode.CachedOnly), ct, enrichT3: urgent.Contains(key)).ConfigureAwait(false);
                if (fresh is not null && !urgent.Contains(key))
                {
                    fresh = CarryT3(fresh, old);
                }

                differs |= !SameEntry(old, fresh);
                Replace(key, fresh);
            }

            if (!differs)
            {
                // Nothing the hub shows has changed (a log was written, a file saved as it was): no push.
                _logger.LogDebug("Rescanned {Names} after file changes: nothing changed", string.Join(", ", changed.Select(c => c.Name)));
                return;
            }

            // A refresh fetches now instead of when due, but only on a machine that fetches at all:
            // one with Agent:AutoFetch off stays a machine whose repositories the agent never writes to.
            var fetches = _options.CurrentValue.AutoFetch.Enabled;
            var since = DateTimeOffset.UtcNow;
            var notes = new Dictionary<(string Root, string Name), Actions.RefreshOutcome>();
            foreach (var key in refreshes.Keys)
            {
                var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                var forced = fetches ? new Git.ForcedFetch(since) : null;
                var entry = await _scanner.ScanEntryAsync(key.Root, key.Name, new ScanRequest(AllowFetch: fetches, SizeMode.Force, forced), ct).ConfigureAwait(false);
                Replace(key, entry);
                notes[key] = Describe(key.Name, entry, forced, stopwatch.ElapsedMilliseconds);
            }

            _last = _last with
            {
                // Listening servers and the disk report are machine facts: read again for a refresh or when they changed,
                // not for every file that is saved.
                Machine = refreshes.Count > 0 || machineChanged ? await _scanner.WithMachineFactsAsync(_last.Machine, entries, ct).ConfigureAwait(false) : _last.Machine,
                ScannedAt = DateTimeOffset.UtcNow,
                Entries = MachineScanner.WithOneGraphPerRepository(entries.OrderBy(e => e.Root, StringComparer.Ordinal).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToList()),
            };
            _knownRemotes?.Update(_last);
            if (changed.Count > 0)
            {
                _logger.LogInformation("Rescanned {Names} after file changes", string.Join(", ", changed.Select(c => c.Name)));
            }

            if (refreshes.Count > 0)
            {
                _logger.LogInformation("Refreshed {Names} as asked from the dashboard", string.Join(", ", refreshes.Keys.Select(c => c.Name)));
            }

            var pushError = await PushAsync(_last, ct).ConfigureAwait(false);
            foreach (var (key, note) in notes)
            {
                Answer(key, pushError is null ? note : new Actions.RefreshOutcome(false, $"Rescanned {key.Name}, but the snapshot could not be pushed to the hub: {pushError}"));
            }
        }
        catch (OperationCanceledException)
        {
            foreach (var waiting in refreshes.Values.SelectMany(w => w))
            {
                waiting.TrySetCanceled(CancellationToken.None);
            }

            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Rescan failed");
            foreach (var key in refreshes.Keys)
            {
                Answer(key, new Actions.RefreshOutcome(false, "The rescan failed: " + ex.Message));
            }
        }
    }

    /// <summary>The T3 Code project and threads from the entry's last full scan, on a rescan that did not ask T3 again.</summary>
    internal static DevEntry CarryT3(DevEntry fresh, DevEntry? old)
    {
        if (old is null)
        {
            return fresh;
        }

        var children = fresh.Children.Count == 0
            ? fresh.Children
            : fresh.Children.Select(c => CarryT3(c, old.Children.FirstOrDefault(o => o.Path == c.Path))).ToList();
        return fresh with { T3 = old.T3, Children = children };
    }

    /// <summary>True when the hub would show the two the same. How long each took to scan does not count.</summary>
    internal static bool SameEntry(DevEntry? a, DevEntry? b) =>
        a is null || b is null
            ? a is null && b is null
            : System.Text.Json.JsonSerializer.Serialize(WithoutTiming(a), SnapshotSchema.JsonOptions) == System.Text.Json.JsonSerializer.Serialize(WithoutTiming(b), SnapshotSchema.JsonOptions);

    private static DevEntry WithoutTiming(DevEntry entry) => entry with
    {
        ScanMs = null,
        Children = entry.Children.Count == 0 ? entry.Children : entry.Children.Select(WithoutTiming).ToList(),
    };

    /// <summary>What a refresh of one entry is reported as. A fetch that failed is a failure: the remote-tracking branches are not current.</summary>
    private static Actions.RefreshOutcome Describe(string name, DevEntry? entry, Git.ForcedFetch? forced, long milliseconds)
    {
        if (entry is null)
        {
            return new Actions.RefreshOutcome(true, $"{name} no longer exists on this machine, so it was removed from the snapshot.");
        }

        if (entry.Error is { } error)
        {
            return new Actions.RefreshOutcome(false, $"Rescanned {name}, but it could not be read as a git repository: {error}");
        }

        if (forced is not null && !forced.Failures.IsEmpty)
        {
            return new Actions.RefreshOutcome(false,
                $"Rescanned {name} and measured its size, but git fetch failed, so its remote-tracking branches may be out of date.\n{string.Join('\n', forced.Failures)}");
        }

        var fetched = forced is null ? "auto-fetch is off on this machine, so nothing was fetched"
            : forced.Fetched == 0 ? "nothing to fetch"
            : forced.Fetched == 1 ? "fetched"
            : $"fetched {forced.Fetched} repositories";
        return new Actions.RefreshOutcome(true, $"Rescanned {name} in {milliseconds} ms: {fetched}, size measured, snapshot pushed.");
    }

    /// <summary>Pushes the snapshot. Returns null when the hub accepted it, otherwise why it did not.</summary>
    private async Task<string?> PushAsync(MachineSnapshot snapshot, CancellationToken ct)
    {
        try
        {
            var response = await _hub.PushAsync(snapshot, ct).ConfigureAwait(false);
            _logger.LogInformation("Pushed {Count} entries in {Ms} ms scan to hub as {Machine}", response.Entries, snapshot.ScanDurationMs, response.MachineId);
            if (_guard?.Confirm() is { } confirmed)
            {
                _logger.LogWarning("Update confirmed: devdash-agent {Version} has reported to the hub (was {Previous}). The previous version has been removed.",
                    confirmed.ToVersion, confirmed.FromVersion);
            }

            return null;
        }
        catch (Exception ex) when (ex is HttpRequestException or InvalidOperationException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            // The hub may be asleep or unreachable; the next scan tries again.
            _logger.LogWarning("Could not push snapshot: {Error}", ex.Message);
            return ex.Message;
        }
    }

    private List<FileSystemWatcher> StartWatchers(IReadOnlyList<string> roots)
    {
        var watchers = new List<FileSystemWatcher>();
        foreach (var root in roots.Where(Directory.Exists))
        {
            try
            {
                var watcher = new FileSystemWatcher(root)
                {
                    IncludeSubdirectories = true,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite,
                };
                void OnChange(object _, FileSystemEventArgs e) => Changed(root, e.FullPath);
                watcher.Changed += OnChange;
                watcher.Created += OnChange;
                watcher.Deleted += OnChange;
                watcher.Renamed += (_, e) => Changed(root, e.FullPath);
                watcher.Error += (_, e) => _logger.LogDebug(e.GetException(), "File watcher error in {Root}", root);
                watcher.EnableRaisingEvents = true;
                watchers.Add(watcher);
            }
            catch (Exception ex) when (ex is IOException or ArgumentException or PlatformNotSupportedException)
            {
                _logger.LogWarning("Could not watch {Root}: {Error}", root, ex.Message);
            }
        }

        return watchers;
    }

    internal void Changed(string root, string fullPath)
    {
        if (EntryToRescan(root, fullPath) is { } name && _pending.Add((root, name)))
        {
            _signal.Release();
        }
    }

    /// <summary>The entry (top-level folder under the root) a change to <paramref name="fullPath"/> calls for a rescan of. Null for noise.</summary>
    internal static string? EntryToRescan(string root, string fullPath)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        var segments = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segments.Length == 0 || segments[0] is "" or "." or ".." || segments[0].StartsWith('.'))
        {
            return null;
        }

        // In .git only a commit, a checkout, staging and local refs matter (the agent's own fetch writes the rest),
        // and only for the entry's own repository or one in a worktree folder.
        var git = Array.FindIndex(segments, s => s.Equals(".git", StringComparison.OrdinalIgnoreCase));
        if (git >= 0 && (git > 2 || !IsWatchedGitPath(segments[(git + 1)..])))
        {
            return null;
        }

        // Build output, caches and logs are noise.
        if (segments.Take(git >= 0 ? git : segments.Length).Any(IgnoredSegments.Contains) || segments[^1] == ".DS_Store"
            || (git < 0 && segments[^1].EndsWith(".log", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        return segments[0];
    }
}
