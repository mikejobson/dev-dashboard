using System.IO.Compression;
using Microsoft.Data.Sqlite;

namespace DevDash.Hub.Backup;

/// <summary>
/// <c>DevDash.Hub restore &lt;backup.zip&gt;</c>: puts a backup back into the data directory, with the hub stopped.
/// What is there now (the database, its write-ahead log and shared-memory files, and the keys folder) is moved
/// into <c>before-restore-&lt;time&gt;</c> beside it, never deleted, and the backup's database and keys take its
/// place. The backup's database is checked before anything is moved. In Docker:
/// <c>docker compose stop hub</c>, <c>docker compose run --rm --no-deps hub restore /data/backups/&lt;file&gt;</c>,
/// <c>docker compose start hub</c> (docs/backup.md).
/// </summary>
public static class BackupRestore
{
    public const string Command = "restore";

    /// <summary>Runs the command. Returns the process exit code: 0 restored, 1 refused or failed, 64 used wrongly.</summary>
    public static int Run(string[] args, string dataDirectory, DateTimeOffset now, TextWriter output, TextWriter error)
    {
        if (args.Length != 2)
        {
            error.WriteLine("Usage: DevDash.Hub restore <backup.zip>   (stop the hub first)");
            return 64;
        }

        try
        {
            var moved = Restore(Path.GetFullPath(args[1]), dataDirectory, now);
            output.WriteLine($"Restored {Path.GetFileName(args[1])} into {dataDirectory}.");
            output.WriteLine(moved is null ? "There was nothing to move aside." : $"What was there before is in {moved}.");
            output.WriteLine("Start the hub again.");
            return 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or SqliteException or InvalidOperationException)
        {
            error.WriteLine($"Nothing was restored: {ex.Message}");
            return 1;
        }
    }

    /// <summary>Restores the backup. Returns the folder the previous files were moved to, or null when there were none.</summary>
    public static string? Restore(string backup, string dataDirectory, DateTimeOffset now)
    {
        if (!File.Exists(backup))
        {
            throw new IOException($"{backup} does not exist.");
        }

        Directory.CreateDirectory(dataDirectory);
        var staging = Path.Combine(dataDirectory, $".restore-{now.UtcDateTime:yyyyMMdd-HHmmss}");
        if (Directory.Exists(staging))
        {
            Directory.Delete(staging, recursive: true);
        }

        // Unpacked and checked to one side first: a backup that is not whole changes nothing.
        Directory.CreateDirectory(staging);
        try
        {
            using (var zip = ZipFile.OpenRead(backup))
            {
                var database = zip.GetEntry(BackupService.DatabaseEntry)
                    ?? throw new InvalidDataException($"{Path.GetFileName(backup)} has no {BackupService.DatabaseEntry}: it is not a DevDash backup.");
                database.ExtractToFile(Path.Combine(staging, BackupService.DatabaseEntry));
                Directory.CreateDirectory(Path.Combine(staging, "keys"));
                foreach (var key in zip.Entries.Where(e => e.FullName.StartsWith(BackupService.KeysEntry, StringComparison.Ordinal) && e.Name.Length > 0))
                {
                    // Only plain file names: nothing in the zip can write outside the keys folder.
                    if (key.Name != Path.GetFileName(key.Name) || key.FullName != BackupService.KeysEntry + key.Name)
                    {
                        throw new InvalidDataException($"Unexpected entry {key.FullName} in the backup.");
                    }

                    key.ExtractToFile(Path.Combine(staging, "keys", key.Name));
                }
            }

            Check(Path.Combine(staging, BackupService.DatabaseEntry));

            string? aside = null;
            string Aside()
            {
                aside ??= Directory.CreateDirectory(Path.Combine(dataDirectory, $"before-restore-{now.UtcDateTime:yyyyMMdd-HHmmss}")).FullName;
                return aside;
            }

            // The log and shared-memory files go too: left beside the restored database, SQLite would replay the
            // old log into it.
            foreach (var file in new[] { "devdash.db", "devdash.db-wal", "devdash.db-shm" })
            {
                var path = Path.Combine(dataDirectory, file);
                if (File.Exists(path))
                {
                    File.Move(path, Path.Combine(Aside(), file));
                }
            }

            var keys = Path.Combine(dataDirectory, "keys");
            if (Directory.Exists(keys))
            {
                Directory.Move(keys, Path.Combine(Aside(), "keys"));
            }

            File.Move(Path.Combine(staging, BackupService.DatabaseEntry), Path.Combine(dataDirectory, "devdash.db"));
            Directory.Move(Path.Combine(staging, "keys"), keys);
            return aside;
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                Directory.Delete(staging, recursive: true);
            }
        }
    }

    /// <summary>Opens the database read-only and asks SQLite whether it is whole.</summary>
    private static void Check(string database)
    {
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false }.ToString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA integrity_check";
        var result = command.ExecuteScalar() as string;
        if (result != "ok")
        {
            throw new InvalidDataException($"The backup's database failed SQLite's integrity check: {result}");
        }
    }
}
