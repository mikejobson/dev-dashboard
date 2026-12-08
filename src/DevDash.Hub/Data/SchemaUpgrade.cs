using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;

namespace DevDash.Hub.Data;

/// <summary>
/// The hub creates its schema with <c>EnsureCreated</c>, which does nothing once a database exists.
/// So a table added in a later version would be missing from a database made by an earlier one.
/// This creates whatever tables and indexes the model has and the database lacks, using the same SQL
/// EF would have used for a new database. It is safe to run on every start.
/// It also adds a column the model has and an existing table lacks, when the column is nullable (so the
/// rows already there need no value): <c>ALTER TABLE … ADD COLUMN</c>. A new column that is not nullable
/// still needs a migration or a reset.
/// </summary>
public static partial class SchemaUpgrade
{
    /// <summary>
    /// The schema this hub writes, stamped in SQLite's <c>PRAGMA user_version</c>. Raise it whenever the model
    /// changes (a test compares the model with <see cref="ModelHash"/> and fails until it is raised). A database
    /// stamped with a higher number was written by a newer hub, and this one refuses to start on it rather than
    /// misread it. Databases from before 0.8.5 carry 0.
    /// </summary>
    public const int Version = 1;

    /// <summary>A hash of the model's CREATE script for <see cref="Version"/>: see <see cref="Fingerprint"/>.</summary>
    public const string ModelHash = "8152181C727DC03E";

    /// <summary>The hash of the model's CREATE script, with line endings made the same on every platform.</summary>
    public static string Fingerprint(DevDashDbContext db) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(db.Database.GenerateCreateScript().ReplaceLineEndings("\n"))))[..16];

    /// <summary>
    /// Brings the database up to this hub's schema: refuses one written by a newer hub, creates what is missing,
    /// checks that every table and column the model needs is there, then stamps <see cref="Version"/>. Throws
    /// <see cref="SchemaMismatchException"/>, with a message for the person running the hub, when it cannot.
    /// Returns what it added.
    /// </summary>
    public static async Task<IReadOnlyList<string>> UpgradeAsync(DevDashDbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
        {
            return [];
        }

        var stamped = await ReadVersionAsync(db, ct);
        if (stamped > Version)
        {
            throw new SchemaMismatchException(
                $"This database was written by a newer DevDash hub (schema {stamped}; this hub understands up to {Version}). " +
                "Run that newer hub version, or restore a backup made by this version (docs/backup.md). Nothing was changed.");
        }

        // EnsureCreated turns write-ahead logging on only for a file it creates itself; reading the version above
        // already created it. The setting is kept in the file, so this is a no-op for every later start.
        await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode = WAL", ct);
        await db.Database.EnsureCreatedAsync(ct);
        var added = await CreateMissingTablesAsync(db, ct);
        if ((await MissingAsync(db, ct)) is { Count: > 0 } missing)
        {
            throw new SchemaMismatchException(
                $"The database lacks {string.Join(", ", missing)}, which this hub needs and cannot add to existing rows. " +
                "Restore a backup made by this version (docs/backup.md), or move devdash.db aside to start with an empty database.");
        }

        if (stamped != Version)
        {
            // The number comes from this constant, not from input.
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync($"PRAGMA user_version = {Version}", ct);
#pragma warning restore EF1002
        }

        return added;
    }

    public static async Task<int> ReadVersionAsync(DevDashDbContext db, CancellationToken ct = default) =>
        await db.Database.SqlQueryRaw<int>("SELECT user_version AS Value FROM pragma_user_version").SingleAsync(ct);

    /// <summary>The tables and <c>Table.Column</c>s the model has and the database does not.</summary>
    public static async Task<IReadOnlyList<string>> MissingAsync(DevDashDbContext db, CancellationToken ct = default)
    {
        var missing = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            if (entity.GetTableName() is not { } table)
            {
                continue;
            }

            var columns = (await db.Database.SqlQuery<string>($"SELECT name AS Value FROM pragma_table_info({table})").ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (columns.Count == 0)
            {
                missing.Add(table);
                continue;
            }

            var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(table, entity.GetSchema());
            missing.AddRange(entity.GetProperties()
                .Select(p => p.GetColumnName(store))
                .OfType<string>()
                .Where(c => !columns.Contains(c))
                .Select(c => $"{table}.{c}"));
        }

        return missing;
    }

    [GeneratedRegex(@"^CREATE TABLE ""(?<name>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex CreateTable();

    [GeneratedRegex(@"^CREATE (?:UNIQUE )?INDEX ""(?<name>[^""]+)"" ON ""(?<table>[^""]+)""", RegexOptions.CultureInvariant)]
    private static partial Regex CreateIndex();

    /// <summary>Returns the names of the tables and indexes it created.</summary>
    public static async Task<IReadOnlyList<string>> CreateMissingTablesAsync(DevDashDbContext db, CancellationToken ct = default)
    {
        if (!db.Database.IsSqlite())
        {
            return [];
        }

        var existing = (await db.Database
                .SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type IN ('table', 'index')")
                .ToListAsync(ct))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var created = new List<string>();
        foreach (var statement in Regex.Split(db.Database.GenerateCreateScript(), @";\s*(?=CREATE |$)").Select(s => s.Trim()).Where(s => s.Length > 0))
        {
            var name = CreateTable().Match(statement) is { Success: true } table ? table.Groups["name"].Value
                : CreateIndex().Match(statement) is { Success: true } index ? index.Groups["name"].Value
                : null;
            if (name is null || existing.Contains(name))
            {
                continue;
            }

            // The statement comes from EF's own model, not from user input.
#pragma warning disable EF1002
            await db.Database.ExecuteSqlRawAsync(statement, ct);
#pragma warning restore EF1002
            existing.Add(name);
            created.Add(name);
        }

        created.AddRange(await AddMissingColumnsAsync(db, ct));
        return created;
    }

    /// <summary>Adds the nullable columns the model has and the database's tables lack. Returns them as <c>Table.Column</c>.</summary>
    private static async Task<IReadOnlyList<string>> AddMissingColumnsAsync(DevDashDbContext db, CancellationToken ct)
    {
        var added = new List<string>();
        foreach (var entity in db.Model.GetEntityTypes())
        {
            if (entity.GetTableName() is not { } table)
            {
                continue;
            }

            var columns = (await db.Database.SqlQuery<string>($"SELECT name AS Value FROM pragma_table_info({table})").ToListAsync(ct))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var store = Microsoft.EntityFrameworkCore.Metadata.StoreObjectIdentifier.Table(table, entity.GetSchema());
            foreach (var property in entity.GetProperties())
            {
                if (property.GetColumnName(store) is not { } column || columns.Contains(column) || !property.IsNullable || columns.Count == 0)
                {
                    continue;
                }

                // Names and types come from EF's own model, not from user input.
#pragma warning disable EF1002
                await db.Database.ExecuteSqlRawAsync($"ALTER TABLE \"{table}\" ADD COLUMN \"{column}\" {property.GetColumnType()} NULL", ct);
#pragma warning restore EF1002
                added.Add($"{table}.{column}");
            }
        }

        return added;
    }
}

/// <summary>The database and this hub's schema do not fit, and the hub must not start on it.</summary>
public sealed class SchemaMismatchException(string message) : Exception(message);
