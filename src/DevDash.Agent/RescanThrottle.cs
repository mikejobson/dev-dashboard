namespace DevDash.Agent;

/// <summary>
/// How often one entry may be rescanned because files in it changed. A busy folder (an editor saving, a
/// coding agent writing all day, a log growing) would otherwise be rescanned every few seconds, and each
/// rescan is two dozen git processes and a walk of the tree. After a rescan the entry waits at least
/// <c>min</c>; when changes are still arriving as soon as it may go again, the wait doubles, up to
/// <c>max</c>; once it has been quiet for a whole wait, it is back to <c>min</c>. Changes that arrive
/// meanwhile are kept, not lost: the entry is rescanned when its wait is over. Not thread-safe: the agent's
/// one loop owns it.
/// </summary>
public sealed class RescanThrottle(TimeSpan min, TimeSpan max)
{
    private readonly Dictionary<(string Root, string Name), (DateTimeOffset Last, TimeSpan Wait)> _state = [];

    public TimeSpan Min { get; } = min;

    public TimeSpan Max { get; } = max < min ? min : max;

    /// <summary>The earliest moment the entry may be rescanned for file changes. Null when it may go now and always could.</summary>
    public DateTimeOffset? NotBefore((string Root, string Name) key) =>
        _state.TryGetValue(key, out var s) ? s.Last + s.Wait : null;

    public bool IsDue((string Root, string Name) key, DateTimeOffset now) => NotBefore(key) is not { } at || now >= at;

    /// <summary>Records a rescan of the entry at <paramref name="now"/> and works out its next wait.</summary>
    public void Scanned((string Root, string Name) key, DateTimeOffset now)
    {
        var wait = Min;
        if (_state.TryGetValue(key, out var s))
        {
            // Rescanned within one wait of being allowed to: changes are still coming, so back off.
            var allowedAt = s.Last + s.Wait;
            if (now - allowedAt < s.Wait)
            {
                wait = TimeSpan.FromTicks(Math.Min(s.Wait.Ticks * 2, Max.Ticks));
            }
        }

        _state[key] = (now, wait);
    }

    /// <summary>Forgets entries not rescanned for a long time, so the table does not grow without end.</summary>
    public void Prune(DateTimeOffset now)
    {
        foreach (var key in _state.Where(s => now - s.Value.Last > Max * 4).Select(s => s.Key).ToList())
        {
            _state.Remove(key);
        }
    }
}
