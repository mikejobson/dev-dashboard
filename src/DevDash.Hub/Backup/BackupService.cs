using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using DevDash.Hub.Auth;
using DevDash.Hub.Data;
using DevDash.Hub.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace DevDash.Hub.Backup;

/// <summary>Hub backups (<c>Hub:Backup</c>, §26).</summary>
public sealed class BackupOptions
{
    /// <summary>Make a backup once a day. A backup can still be made on demand from the Machines page when this is off.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How many backup files to keep in the backups folder; older ones are deleted after each new one.</summary>
    public int Keep { get; set; } = 7;

    /// <summary>Where backups go. Empty: <c>backups</c> in the data directory (<c>/data/backups</c> in Docker).</summary>
    public string Directory { get; set; } = "";
}

/// <summary>One backup file in the backups folder.</summary>
public sealed record BackupFile(string Name, long Bytes, DateTimeOffset CreatedAt);

/// <summary>How the last backup went. Kept in <c>status.json</c> beside the backups, so it survives a restart and a database that cannot be written.</summary>
public sealed record BackupStatus
{
    public DateTimeOffset? LastSuccessAt { get; init; }
    public string? LastFile { get; init; }
    public long? LastBytes { get; init; }
    public DateTimeOffset? LastAttemptAt { get; init; }

    /// <summary>Why the last attempt failed. Null when it worked.</summary>
    public string? LastError { get; init; }
}

/// <summary>The space left on the disk that holds the data directory.</summary>
public sealed record DiskSpace(long FreeBytes, long TotalBytes)
{
    public double FreePercent => TotalBytes <= 0 ? 100 : 100.0 * FreeBytes / TotalBytes;
}

/// <summary>
/// Consistent backups of everything in the data volume that cannot be made again: the SQLite database (agent key
/// bindings, MCP tokens, alert settings and their encrypted secrets, notes and tags, history, archive records) and
/// the data-protection keys that decrypt the secrets. A backup is one zip: <c>devdash.db</c>, written by SQLite's
/// <c>VACUUM INTO</c> so it is whole and consistent whatever the write-ahead log holds, the <c>keys</c> folder, and
/// <c>backup.json</c>. Restored with <c>DevDash.Hub restore &lt;zip&gt;</c> (<see cref="BackupRestore"/>).
/// </summary>
public sealed partial class BackupService(
    IDbContextFactory<DevDashDbContext> dbFactory,
    IOptionsMonitor<HubOptions> options,
    IHostEnvironment environment,
    DashboardNotifier notifier,
    TimeProvider time,
    ILogger<BackupService> logger)
{
    public const string Prefix = "devdash-backup-";
    public const string DatabaseEntry = "devdash.db";
    public const string KeysEntry = "keys/";
    public const string ManifestEntry = "backup.json";
    private const string StatusFile = "status.json";

    [GeneratedRegex(@"^devdash-backup-\d{8}-\d{6}(-\d{1,3})?\.zip\z", RegexOptions.CultureInvariant)]
    private static partial Regex FileName();

    private readonly SemaphoreSlim _one = new(1, 1);
    private BackupStatus? _status;

    public BackupOptions Options => options.CurrentValue.Backup;

    public string DataDirectory => HubPaths.DataDirectory(environment, options.CurrentValue);

    public string Directory
    {
        get
        {
            var configured = Options.Directory;
            return string.IsNullOrWhiteSpace(configured)
                ? Path.Combine(DataDirectory, "backups")
                : Path.IsPathRooted(configured) ? configured : Path.Combine(DataDirectory, configured);
        }
    }

    public static bool IsBackupName(string? name) => name is not null && FileName().IsMatch(name);

    /// <summary>How the last backup went, read from <c>status.json</c> the first time.</summary>
    public BackupStatus Status => _status ??= ReadStatus();

    /// <summary>The backups there are, newest first.</summary>
    public IReadOnlyList<BackupFile> List()
    {
        try
        {
            return new DirectoryInfo(Directory).Exists
                ? new DirectoryInfo(Directory).EnumerateFiles(Prefix + "*.zip")
                    .Where(f => IsBackupName(f.Name))
                    .OrderByDescending(f => f.Name, StringComparer.Ordinal)
                    .Select(f => new BackupFile(f.Name, f.Length, new DateTimeOffset(f.LastWriteTimeUtc, TimeSpan.Zero)))
                    .ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>Opens a backup for download. Null for anything that is not a backup file in the backups folder.</summary>
    public FileStream? OpenRead(string name)
    {
        if (!IsBackupName(name))
        {
            return null;
        }

        var path = Path.Combine(Directory, name);
        return File.Exists(path) ? new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read) : null;
    }

    /// <summary>Space on the disk that holds the data directory, or null when the system will not say.</summary>
    public DiskSpace? Disk()
    {
        try
        {
            var dir = DataDirectory;
            var drive = new DriveInfo(OperatingSystem.IsWindows() ? Path.GetPathRoot(Path.GetFullPath(dir))! : dir);
            return new DiskSpace(drive.AvailableFreeSpace, drive.TotalSize);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    /// <summary>
    /// True when the daily backup should be made now: backups are on, and none has worked today (the hub's local
    /// day). After a failure it waits an hour before trying again.
    /// </summary>
    public bool IsDue(DateTimeOffset now, TimeZoneInfo zone)
    {
        if (!Options.Enabled)
        {
            return false;
        }

        var status = Status;
        if (status.LastSuccessAt is { } done && TimeZoneInfo.ConvertTime(done, zone).Date >= TimeZoneInfo.ConvertTime(now, zone).Date)
        {
            return false;
        }

        return status.LastError is null || status.LastAttemptAt is not { } tried || now - tried >= TimeSpan.FromHours(1);
    }

    /// <summary>Makes a backup now. Never throws for a disk or database problem: the result says what went wrong.</summary>
    public async Task<(BackupFile? File, string? Error)> CreateAsync(string reason, CancellationToken ct = default)
    {
        await _one.WaitAsync(ct);
        var now = time.GetUtcNow();
        var dir = Directory;
        string? temporaryDb = null;
        string? temporaryZip = null;
        try
        {
            System.IO.Directory.CreateDirectory(dir);
            var name = FreeName(dir, now);
            temporaryDb = Path.Combine(dir, $".{name}.db.tmp");
            temporaryZip = Path.Combine(dir, $".{name}.tmp");

            // VACUUM INTO writes a whole, consistent copy from a read transaction: what the write-ahead log holds
            // is in it, and the hub keeps working while it runs.
            int schema;
            await using (var db = await dbFactory.CreateDbContextAsync(ct))
            {
                await db.Database.ExecuteSqlRawAsync("VACUUM INTO {0}", [temporaryDb], ct);
                schema = await db.Database.SqlQueryRaw<int>("SELECT user_version AS Value FROM pragma_user_version").SingleAsync(ct);
            }

            var keys = Path.Combine(DataDirectory, "keys");
            var keyFiles = System.IO.Directory.Exists(keys) ? System.IO.Directory.GetFiles(keys, "*.xml") : [];
            await using (var zipStream = new FileStream(temporaryZip, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(zipStream, ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(temporaryDb, DatabaseEntry, CompressionLevel.Optimal);
                foreach (var key in keyFiles)
                {
                    zip.CreateEntryFromFile(key, KeysEntry + Path.GetFileName(key), CompressionLevel.Optimal);
                }

                var manifest = zip.CreateEntry(ManifestEntry);
                await using var writer = manifest.Open();
                await JsonSerializer.SerializeAsync(writer, new
                {
                    createdAt = now,
                    hubVersion = Updates.HubVersion.Current,
                    schemaVersion = schema,
                    reason,
                    keys = keyFiles.Length,
                }, cancellationToken: ct);
            }

            var final = Path.Combine(dir, name);
            File.Move(temporaryZip, final);
            temporaryZip = null;
            var file = new BackupFile(name, new FileInfo(final).Length, now);
            var removed = Prune(dir);
            WriteStatus(new BackupStatus { LastSuccessAt = now, LastFile = name, LastBytes = file.Bytes, LastAttemptAt = now });
            logger.LogInformation("Backup {Name} made ({Reason}): {Size}, {Keys} data-protection key(s); {Removed} old backup(s) removed",
                name, reason, Fmt.Size(file.Bytes), keyFiles.Length, removed);
            return (file, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            logger.LogError(ex, "Backup failed ({Reason})", reason);
            WriteStatus(Status with { LastAttemptAt = now, LastError = ex.Message });
            return (null, ex.Message);
        }
        finally
        {
            Delete(temporaryDb);
            Delete(temporaryZip);
            notifier.Notify(DashboardChange.Machines);
            _one.Release();
        }
    }

    /// <summary>
    /// Moves everything in the write-ahead log into the database file and empties the log, so the <c>.db</c> file on
    /// its own is up to date and the log does not keep the size of its busiest moment. Returns false when a reader
    /// kept it from finishing (the next one will).
    /// </summary>
    public async Task<bool> CheckpointAsync(CancellationToken ct = default)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var connection = db.Database.GetDbConnection();
        await db.Database.OpenConnectionAsync(ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA wal_checkpoint(TRUNCATE)";
        await using var reader = await command.ExecuteReaderAsync(ct);
        return await reader.ReadAsync(ct) && reader.GetInt32(0) == 0;
    }

    private static string FreeName(string dir, DateTimeOffset now)
    {
        var stamp = Prefix + now.UtcDateTime.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var name = stamp + ".zip";
        for (var i = 2; File.Exists(Path.Combine(dir, name)); i++)
        {
            name = $"{stamp}-{i}.zip";
        }

        return name;
    }

    private int Prune(string dir)
    {
        var keep = Math.Clamp(Options.Keep, 1, 1000);
        var removed = 0;
        foreach (var old in List().Skip(keep))
        {
            try
            {
                File.Delete(Path.Combine(dir, old.Name));
                removed++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning("Could not remove old backup {Name}: {Error}", old.Name, ex.Message);
            }
        }

        return removed;
    }

    private BackupStatus ReadStatus()
    {
        try
        {
            var path = Path.Combine(Directory, StatusFile);
            if (File.Exists(path) && JsonSerializer.Deserialize<BackupStatus>(File.ReadAllText(path)) is { } saved)
            {
                return saved;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            // Worked out from the files below.
        }

        return List().FirstOrDefault() is { } newest
            ? new BackupStatus { LastSuccessAt = newest.CreatedAt, LastFile = newest.Name, LastBytes = newest.Bytes, LastAttemptAt = newest.CreatedAt }
            : new BackupStatus();
    }

    private void WriteStatus(BackupStatus status)
    {
        _status = status;
        try
        {
            System.IO.Directory.CreateDirectory(Directory);
            File.WriteAllText(Path.Combine(Directory, StatusFile), JsonSerializer.Serialize(status));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Kept in memory; a full disk is what the alert is for.
        }
    }

    private static void Delete(string? path)
    {
        try
        {
            if (path is not null && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }
}
