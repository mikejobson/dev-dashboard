using System.Net;
using System.Reflection;
using DevDash.Hub.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// The schema version (§26): stamped in <c>PRAGMA user_version</c>, an older database upgraded and readable in every
/// table, a newer one refused before anything is changed, and one missing what cannot be added refused too.
/// </summary>
public sealed class SchemaVersionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("devdash-schema-").FullName;

    private string File => Path.Combine(_root, "devdash.db");

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private DevDashDbContext Open() =>
        new(new DbContextOptionsBuilder<DevDashDbContext>().UseSqlite($"Data Source={File};Pooling=False").Options);

    private async Task ExecuteAsync(params string[] statements)
    {
        await using var db = Open();
        foreach (var sql in statements)
        {
#pragma warning disable EF1002 // test SQL
            await db.Database.ExecuteSqlRawAsync(sql);
#pragma warning restore EF1002
        }
    }

    [Fact]
    public async Task The_schema_version_is_raised_whenever_the_model_changes()
    {
        await using var db = Open();
        Assert.True(SchemaUpgrade.ModelHash == SchemaUpgrade.Fingerprint(db),
            $"The hub's model changed. Raise SchemaUpgrade.Version and set SchemaUpgrade.ModelHash to \"{SchemaUpgrade.Fingerprint(db)}\".");
    }

    [Fact]
    public async Task A_database_from_an_older_hub_is_upgraded_stamped_and_every_table_reads()
    {
        // As a 0.8.3 hub left it: no version stamp, without the column 0.8.4 added, without a table, with a row.
        await using (var db = Open())
        {
            await db.Database.EnsureCreatedAsync();
        }

        await ExecuteAsync(
            "ALTER TABLE \"AgentActions\" DROP COLUMN \"LeaseExpiredAt\"",
            "DROP TABLE \"IssueThreads\"",
            "INSERT INTO \"AgentActions\" (\"MachineId\", \"MachineName\", \"Kind\", \"ActionJson\", \"CommandLine\", \"RepoPath\", \"QueuedBy\", \"Status\", \"QueuedAt\", \"ExpiresAt\") " +
            "VALUES ('mac', 'mac-host', 'Fetch', '{{}}', 'git fetch', '/dev/widget', 'me', 'Failed', '2026-11-01 10:00:00+00:00', '2026-11-01 10:10:00+00:00')",
            "PRAGMA user_version = 0");

        using var hub = new HubFactory { DatabaseFile = File };
        hub.Settings["Hub:DataDirectory"] = _root;
        Assert.Equal(HttpStatusCode.OK, (await hub.CreateClient().GetAsync("/healthz")).StatusCode);

        await using var after = await hub.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync();
        Assert.Equal(SchemaUpgrade.Version, await SchemaUpgrade.ReadVersionAsync(after));
        Assert.Empty(await SchemaUpgrade.MissingAsync(after));
        var kept = await after.AgentActions.SingleAsync();
        Assert.Equal(("mac", "git fetch", (DateTimeOffset?)null), (kept.MachineId, kept.CommandLine, kept.LeaseExpiredAt));

        // Every table the model has reads through EF, column for column.
        var read = typeof(SchemaVersionTests).GetMethod(nameof(ReadAllAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        foreach (var entity in after.Model.GetEntityTypes().Where(e => e.GetTableName() is not null))
        {
            await (Task)read.MakeGenericMethod(entity.ClrType).Invoke(null, [after])!;
        }
    }

    private static async Task ReadAllAsync<T>(DevDashDbContext db) where T : class => await db.Set<T>().AsNoTracking().ToListAsync();

    [Fact]
    public async Task A_database_from_a_newer_hub_is_refused_and_left_alone()
    {
        await ExecuteAsync($"PRAGMA user_version = {SchemaUpgrade.Version + 1}");

        await using var db = Open();
        var refused = await Assert.ThrowsAsync<SchemaMismatchException>(() => SchemaUpgrade.UpgradeAsync(db));

        Assert.Contains("newer DevDash hub", refused.Message);
        Assert.Contains("Nothing was changed", refused.Message);
        Assert.Empty(await db.Database.SqlQueryRaw<string>("SELECT name AS Value FROM sqlite_master WHERE type = 'table'").ToListAsync());
        Assert.Equal(SchemaUpgrade.Version + 1, await SchemaUpgrade.ReadVersionAsync(db));
    }

    [Fact]
    public async Task A_hub_does_not_start_on_a_database_from_a_newer_hub()
    {
        await ExecuteAsync($"PRAGMA user_version = {SchemaUpgrade.Version + 1}");
        using var hub = new HubFactory { DatabaseFile = File };
        hub.Settings["Hub:DataDirectory"] = _root;

        Assert.ThrowsAny<Exception>(() => hub.CreateClient());
    }

    [Fact]
    public async Task A_database_missing_a_column_that_cannot_be_added_is_refused_and_not_stamped()
    {
        await using (var db = Open())
        {
            await db.Database.EnsureCreatedAsync();
        }

        await ExecuteAsync("ALTER TABLE \"AgentActions\" DROP COLUMN \"CommandLine\"", "PRAGMA user_version = 0");

        await using var again = Open();
        var refused = await Assert.ThrowsAsync<SchemaMismatchException>(() => SchemaUpgrade.UpgradeAsync(again));

        Assert.Contains("AgentActions.CommandLine", refused.Message);
        Assert.Equal(0, await SchemaUpgrade.ReadVersionAsync(again));
    }
}
