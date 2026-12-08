using System.Collections.Concurrent;

namespace DevDash.Agent;

/// <summary>
/// Entries waiting to be rescanned, each stamped with when it was asked for. A full scan settles only what
/// was asked for before it started: a change, or an action's request, that arrives while it runs may not be
/// in what it read, so it stays. Thread-safe: the file watchers and the action worker add, the agent's loop takes.
/// </summary>
public sealed class PendingRescans
{
    private readonly ConcurrentDictionary<(string Root, string Name), (long Sequence, bool Urgent)> _items = new();
    private long _sequence;

    public bool IsEmpty => _items.IsEmpty;

    /// <summary>
    /// Asks for a rescan of the entry. <paramref name="urgent"/>: an agent action changed it, so it is rescanned
    /// at once rather than when the file-change throttle allows. True when the entry was not waiting already.
    /// </summary>
    public bool Add((string Root, string Name) key, bool urgent = false)
    {
        var sequence = Interlocked.Increment(ref _sequence);
        var added = true;
        _items.AddOrUpdate(key, (sequence, urgent), (_, old) =>
        {
            added = false;
            return (sequence, urgent || old.Urgent);
        });
        return added;
    }

    /// <summary>Where the requests stand now. Pass it to <see cref="SettleUpTo"/> after a full scan that started here.</summary>
    public long Mark() => Interlocked.Read(ref _sequence);

    /// <summary>Drops every request made at or before <paramref name="mark"/>: the full scan has read those entries since.</summary>
    public void SettleUpTo(long mark)
    {
        foreach (var item in _items)
        {
            if (item.Value.Sequence <= mark)
            {
                _items.TryRemove(item);
            }
        }
    }

    /// <summary>What is waiting, oldest request first.</summary>
    public IReadOnlyList<(string Root, string Name, long Sequence, bool Urgent)> Waiting() =>
        _items.Select(i => (i.Key.Root, i.Key.Name, i.Value.Sequence, i.Value.Urgent)).OrderBy(i => i.Sequence).ToList();

    /// <summary>Takes the entry off the list, unless it was asked for again after <paramref name="sequence"/>: then that later request stays.</summary>
    public void Taken((string Root, string Name) key, long sequence)
    {
        if (_items.TryGetValue(key, out var value) && value.Sequence == sequence)
        {
            _items.TryRemove(new KeyValuePair<(string, string), (long, bool)>(key, value));
        }
    }
}
