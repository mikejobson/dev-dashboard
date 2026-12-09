using System.Collections.Concurrent;
using DevDash.Contracts;

namespace DevDash.Agent.Scanning;

/// <summary>
/// What one full scan spends its time on (§29): every git process and the slow steps around them, added up by
/// name, and each top-level entry's share. It flows with the scan's async context, so the code that runs git
/// needs no parameter for it: <see cref="Start"/> returns null outside a scan, and costs nothing then.
/// Durations come from the <see cref="TimeProvider"/> the scan was begun with.
/// </summary>
public sealed class ScanCost
{
    private static readonly AsyncLocal<ScanCost?> CurrentScan = new();
    private static readonly AsyncLocal<Entry?> CurrentEntry = new();

    private readonly TimeProvider _time;
    private readonly ConcurrentDictionary<string, Totals> _steps = new(StringComparer.Ordinal);
    private readonly ConcurrentQueue<Entry> _entries = new();
    private int _gitCalls;
    private int _gitTimeouts;

    private ScanCost(TimeProvider time) => _time = time;

    /// <summary>The scan this code runs in, or null.</summary>
    public static ScanCost? Current => CurrentScan.Value;

    /// <summary>
    /// Starts recording for the calling async method and everything it awaits. Call it at the top of the
    /// method that runs the scan: the recorder is gone again once that method returns.
    /// </summary>
    public static ScanCost Begin(TimeProvider time)
    {
        var cost = new ScanCost(time);
        CurrentScan.Value = cost;
        CurrentEntry.Value = null;
        return cost;
    }

    /// <summary>
    /// Counts what the calling async method awaits from here on towards the entry at <paramref name="path"/>.
    /// A no-op outside a scan.
    /// </summary>
    public static Entry? BeginEntry(string path)
    {
        if (CurrentScan.Value is not { } scan)
        {
            return null;
        }

        var entry = new Entry(path, scan._time);
        scan._entries.Enqueue(entry);
        CurrentEntry.Value = entry;
        return entry;
    }

    /// <summary>Times one call or step, to be added under <paramref name="name"/> when disposed. Null outside a scan.</summary>
    public static Timer? Start(string name) =>
        CurrentScan.Value is { } scan ? new Timer(scan, CurrentEntry.Value, name, scan._time.GetTimestamp()) : null;

    /// <summary>
    /// The name a git call is added up under: the command, and for the commands the scan runs in more than
    /// one way, which way (<c>git log --not --remotes</c>, <c>git stash list</c>). Never a path, a ref or a value.
    /// </summary>
    public static string GitName(IReadOnlyList<string> args)
    {
        var command = Git.GitRunner.Command(args);
        if (command is null)
        {
            return "git";
        }

        var rest = args.SkipWhile(a => a != command).Skip(1).ToList();
        return command switch
        {
            "stash" or "worktree" or "remote" or "submodule" or "config" when rest.Count > 0 && !rest[0].StartsWith('-') => $"git {command} {rest[0]}",
            "log" when rest.Contains("--cherry-mark") => "git log --cherry-mark",
            "log" when rest.Contains("--all") => "git log --all",
            "log" when rest.Contains("--remotes") => "git log --not --remotes",
            "log" when rest.Contains("-1") => "git log -1",
            "for-each-ref" when rest.Any(a => a.StartsWith("--merged", StringComparison.Ordinal)) => "git for-each-ref --merged",
            "rev-list" when rest.Contains("--merges") => "git rev-list --merges",
            "ls-files" when rest.Contains("-v") => "git ls-files -v",
            _ => "git " + command,
        };
    }

    private void Add(string name, TimeSpan elapsed, bool timedOut, Entry? entry)
    {
        var totals = _steps.GetOrAdd(name, _ => new Totals());
        totals.Add(elapsed, timedOut);
        if (name.StartsWith("git", StringComparison.Ordinal))
        {
            Interlocked.Increment(ref _gitCalls);
            if (timedOut)
            {
                Interlocked.Increment(ref _gitTimeouts);
            }

            entry?.CountGit(timedOut, network: name is "git fetch" or "git ls-remote");
        }
    }

    /// <summary>The summary that goes in the snapshot: the costliest few of each, nothing more.</summary>
    public ScanHealth Summarise(DateTimeOffset scannedAt, TimeSpan duration, int parallelism, int retried, string? lastError, DateTimeOffset? lastErrorAt) => new()
    {
        ScannedAt = scannedAt,
        DurationMs = (long)duration.TotalMilliseconds,
        Parallelism = parallelism,
        GitCalls = Volatile.Read(ref _gitCalls),
        GitTimeouts = Volatile.Read(ref _gitTimeouts),
        Retried = retried,
        SlowestEntries = _entries
            .GroupBy(e => e.Path, StringComparer.Ordinal)
            .Select(g => new EntryCost
            {
                Path = g.Key,
                Ms = g.Sum(e => e.Ms),
                GitCalls = g.Sum(e => e.GitCalls),
                GitTimeouts = g.Sum(e => e.GitTimeouts),
            })
            .OrderByDescending(e => e.Ms)
            .ThenBy(e => e.Path, StringComparer.Ordinal)
            .Take(ScanHealth.MaxRows)
            .ToList(),
        Commands = Commands().Take(ScanHealth.MaxRows).ToList(),
        LastError = lastError,
        LastErrorAt = lastErrorAt,
    };

    /// <summary>Every command and step this scan timed, costliest first.</summary>
    public IReadOnlyList<CommandCost> Commands() => _steps
        .Select(s => s.Value.ToCost(s.Key))
        .OrderByDescending(c => c.TotalMs)
        .ThenBy(c => c.Name, StringComparer.Ordinal)
        .ToList();

    private sealed class Totals
    {
        private readonly Lock _lock = new();
        private int _calls;
        private TimeSpan _total;
        private TimeSpan _max;
        private int _timedOut;

        public void Add(TimeSpan elapsed, bool timedOut)
        {
            lock (_lock)
            {
                _calls++;
                _total += elapsed;
                _max = elapsed > _max ? elapsed : _max;
                _timedOut += timedOut ? 1 : 0;
            }
        }

        public CommandCost ToCost(string name)
        {
            lock (_lock)
            {
                return new CommandCost
                {
                    Name = name,
                    Calls = _calls,
                    TotalMs = (long)_total.TotalMilliseconds,
                    MaxMs = (long)_max.TotalMilliseconds,
                    TimedOut = _timedOut,
                };
            }
        }
    }

    /// <summary>One top-level entry's share. Its time is set by <see cref="Stop"/>; scanned twice (a retry), the two add up.</summary>
    public sealed class Entry
    {
        private readonly TimeProvider _time;
        private readonly long _started;
        private int _gitCalls;
        private int _gitTimeouts;

        internal Entry(string path, TimeProvider time)
        {
            Path = path;
            _time = time;
            _started = time.GetTimestamp();
        }

        public string Path { get; }

        public long Ms { get; private set; }

        public int GitCalls => Volatile.Read(ref _gitCalls);

        public int GitTimeouts => Volatile.Read(ref _gitTimeouts);

        /// <summary>Local git calls (not fetch or ls-remote) that timed out: worth trying again when the machine is less busy.</summary>
        public int LocalTimeouts => Volatile.Read(ref _localTimeouts);

        private int _localTimeouts;

        internal void CountGit(bool timedOut, bool network)
        {
            Interlocked.Increment(ref _gitCalls);
            if (timedOut)
            {
                Interlocked.Increment(ref _gitTimeouts);
                if (!network)
                {
                    Interlocked.Increment(ref _localTimeouts);
                }
            }
        }

        /// <summary>Ends the entry's clock and returns how long it ran.</summary>
        public long Stop()
        {
            Ms = (long)_time.GetElapsedTime(_started).TotalMilliseconds;
            return Ms;
        }
    }

    /// <summary>One timed call. Dispose adds it; <see cref="Finish"/> first to say whether it timed out.</summary>
    public sealed class Timer : IDisposable
    {
        private readonly ScanCost _scan;
        private readonly Entry? _entry;
        private readonly string _name;
        private readonly long _started;
        private bool _timedOut;
        private int _done;

        internal Timer(ScanCost scan, Entry? entry, string name, long started)
        {
            _scan = scan;
            _entry = entry;
            _name = name;
            _started = started;
        }

        public void Finish(bool timedOut) => _timedOut = timedOut;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _done, 1) == 0)
            {
                _scan.Add(_name, _scan._time.GetElapsedTime(_started), _timedOut, _entry);
            }
        }
    }
}
