using System.Text.Json;
using DevDash.Contracts;

namespace DevDash.Agent.Actions;

/// <summary>
/// Results the agent could not deliver to the hub, kept in a small file so they survive a hub restart, a network
/// outage and an agent restart. <see cref="ActionWorker"/> sends them again before each poll until the hub takes
/// them or says it never will (404), for up to <see cref="KeepFor"/>. A hub from 0.8.5 accepts a result that
/// arrives after it gave up waiting and corrects its record; an older one answers 404 and the entry is dropped.
/// </summary>
public sealed class UnreportedResults
{
    /// <summary>How long an undelivered result is kept trying.</summary>
    public static readonly TimeSpan KeepFor = TimeSpan.FromDays(7);

    /// <summary>Most results kept; the oldest go first.</summary>
    public const int Keep = 200;

    private readonly string? _file;
    private readonly Lock _lock = new();
    private List<Entry> _entries;

    /// <param name="file">Where to keep them. Null keeps them in memory only (tests, or a machine whose state folder cannot be written).</param>
    public UnreportedResults(string? file)
    {
        _file = file;
        _entries = Load(file);
    }

    /// <summary>The default file: beside the agent's other state, in the user's local application data.</summary>
    public static string DefaultFile() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify),
        "devdash", "agent-unreported.json");

    public sealed record Entry
    {
        public required string Id { get; init; }
        public required ActionResultRequest Result { get; init; }
        public DateTimeOffset FirstFailedAt { get; init; }
    }

    public int Count
    {
        get
        {
            lock (_lock)
            {
                return _entries.Count;
            }
        }
    }

    /// <summary>The results still to deliver, oldest first, without those older than <see cref="KeepFor"/>.</summary>
    public IReadOnlyList<Entry> Pending(DateTimeOffset now)
    {
        lock (_lock)
        {
            var before = _entries.Count;
            _entries.RemoveAll(e => now - e.FirstFailedAt > KeepFor);
            if (_entries.Count != before)
            {
                Save();
            }

            return [.. _entries];
        }
    }

    public void Add(string id, ActionResultRequest result, DateTimeOffset now)
    {
        lock (_lock)
        {
            _entries.RemoveAll(e => e.Id == id);
            _entries.Add(new Entry { Id = id, Result = result, FirstFailedAt = now });
            if (_entries.Count > Keep)
            {
                _entries = _entries.OrderBy(e => e.FirstFailedAt).Skip(_entries.Count - Keep).ToList();
            }

            Save();
        }
    }

    public void Remove(string id)
    {
        lock (_lock)
        {
            if (_entries.RemoveAll(e => e.Id == id) > 0)
            {
                Save();
            }
        }
    }

    private void Save()
    {
        if (_file is null)
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_file)!);
            var temp = _file + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(_entries, SnapshotSchema.JsonOptions));
            File.Move(temp, _file, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory: the results are still sent again until the agent restarts.
        }
    }

    private static List<Entry> Load(string? file)
    {
        if (file is null)
        {
            return [];
        }

        try
        {
            return File.Exists(file) ? JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file), SnapshotSchema.JsonOptions) ?? [] : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return [];
        }
    }
}
