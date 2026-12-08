using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using DevDash.Contracts;
using DevDash.Hub.Alerts;
using DevDash.Hub.Backup;
using DevDash.Hub.Data;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// Backups (§26, docs/backup.md): a consistent copy of the database and the data-protection keys, kept for a few
/// days, downloadable, and restored by the hub's own <c>restore</c> command into a hub that works as before: its
/// agent keys still sign agents in and its saved alert secrets still decrypt.
/// </summary>
public sealed class BackupTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("devdash-backup-").FullName;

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

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static readonly DateTimeOffset Start = new(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);

    private HubFactory Hub(string dataDirectory, TimeProvider? clock = null, string? databaseFile = null, int keep = 7)
    {
        var factory = new HubFactory { Time = clock, DatabaseFile = databaseFile };
        factory.Settings["Hub:DataDirectory"] = dataDirectory;
        factory.Settings["Hub:Backup:Keep"] = keep.ToString(System.Globalization.CultureInfo.InvariantCulture);
        factory.Settings["Hub:Backup:Enabled"] = "true";
        return factory;
    }

    private static BackupService Backups(HubFactory factory) => factory.Services.GetRequiredService<BackupService>();

    private static Task<HttpResponseMessage> PushAsync(HttpClient agent, string machineId = "laptop") =>
        agent.PostAsync("/api/v1/snapshots", JsonContent.Create(HubFactory.Snapshot(machineId), options: SnapshotSchema.JsonOptions));

    [Fact]
    public async Task A_backup_restores_into_a_hub_whose_agent_keys_and_alert_secrets_still_work()
    {
        var before = Path.Combine(_root, "before");
        string agentKey;
        string zip;
        using (var hub = Hub(before))
        {
            agentKey = await hub.IssueKeyAsync("laptop");
            (await PushAsync(hub.CreateAgentClient(agentKey))).EnsureSuccessStatusCode();
            var settings = hub.Services.GetRequiredService<AlertSettings>();
            var edited = await settings.GetAsync();
            edited.Channels.Ntfy.Enabled = true;
            await settings.SaveAsync(edited, new Dictionary<string, string?> { ["Channels:Ntfy:Topic"] = "topic-kept-secret" }, "me");

            var (file, error) = await Backups(hub).CreateAsync("test");
            Assert.Null(error);
            zip = Path.Combine(Backups(hub).Directory, file!.Name);
            Assert.Equal(Path.Combine(before, "backups"), Backups(hub).Directory);

            using var archive = ZipFile.OpenRead(zip);
            Assert.NotNull(archive.GetEntry("devdash.db"));
            Assert.NotNull(archive.GetEntry("backup.json"));
            Assert.Contains(archive.Entries, e => e.FullName.StartsWith("keys/", StringComparison.Ordinal) && e.Name.EndsWith(".xml", StringComparison.Ordinal));
            Assert.Equal(file.Name, Assert.Single(Backups(hub).List()).Name);
            Assert.Equal(file.Name, Backups(hub).Status.LastFile);
        }

        // On another disk, with nothing there yet: restore, then start a hub on what it put back.
        var after = Path.Combine(_root, "after");
        using var output = new StringWriter();
        Assert.Equal(0, BackupRestore.Run(["restore", zip], after, Start, output, TextWriter.Null));
        Assert.Contains("There was nothing to move aside.", output.ToString());
        Assert.True(File.Exists(Path.Combine(after, "devdash.db")));

        using var restored = Hub(after, databaseFile: Path.Combine(after, "devdash.db"));
        Assert.Equal(HttpStatusCode.OK, (await PushAsync(restored.CreateAgentClient(agentKey))).StatusCode); // the same key, still bound to its machine
        Assert.Equal(HttpStatusCode.Forbidden, (await PushAsync(restored.CreateAgentClient(agentKey), "someone-else")).StatusCode);
        var alerts = await restored.Services.GetRequiredService<AlertSettings>().GetAsync();
        Assert.Equal("topic-kept-secret", alerts.Channels.Ntfy.Topic); // decrypted with the restored keys
    }

    [Fact]
    public void A_restore_moves_what_was_there_aside_and_drops_the_old_write_ahead_log()
    {
        var data = Path.Combine(_root, "data");
        var zip = MakeBackup(Path.Combine(_root, "made"), rows: 3);
        Directory.CreateDirectory(Path.Combine(data, "keys"));
        File.WriteAllText(Path.Combine(data, "devdash.db"), "old database");
        File.WriteAllText(Path.Combine(data, "devdash.db-wal"), "old log");
        File.WriteAllText(Path.Combine(data, "devdash.db-shm"), "old shm");
        File.WriteAllText(Path.Combine(data, "keys", "key-old.xml"), "<old/>");

        var aside = BackupRestore.Restore(zip, data, Start);

        Assert.Equal(Path.Combine(data, "before-restore-20261208-030000"), aside);
        Assert.Equal("old database", File.ReadAllText(Path.Combine(aside!, "devdash.db")));
        Assert.Equal("old log", File.ReadAllText(Path.Combine(aside!, "devdash.db-wal")));
        Assert.True(File.Exists(Path.Combine(aside!, "keys", "key-old.xml")));
        Assert.False(File.Exists(Path.Combine(data, "devdash.db-wal")));
        Assert.False(File.Exists(Path.Combine(data, "devdash.db-shm")));
        Assert.Equal(["key-new.xml"], Directory.GetFiles(Path.Combine(data, "keys")).Select(Path.GetFileName));
        Assert.Equal(3L, Count(Path.Combine(data, "devdash.db")));
        Assert.Empty(Directory.GetDirectories(data, ".restore-*"));
    }

    [Fact]
    public void A_backup_that_is_not_whole_changes_nothing()
    {
        var data = Path.Combine(_root, "data");
        Directory.CreateDirectory(data);
        File.WriteAllText(Path.Combine(data, "devdash.db"), "current");

        // Not a DevDash backup.
        var other = Path.Combine(_root, "other.zip");
        using (var zip = ZipFile.Open(other, ZipArchiveMode.Create))
        {
            zip.CreateEntry("readme.txt");
        }

        var error = new StringWriter();
        Assert.Equal(1, BackupRestore.Run(["restore", other], data, Start, TextWriter.Null, error));
        Assert.Contains("not a DevDash backup", error.ToString());

        // A database that is not a database.
        var broken = Path.Combine(_root, "broken.zip");
        using (var zip = ZipFile.Open(broken, ZipArchiveMode.Create))
        {
            using var writer = new StreamWriter(zip.CreateEntry("devdash.db").Open());
            writer.Write(new string('x', 8192));
        }

        Assert.Equal(1, BackupRestore.Run(["restore", broken], data, Start, TextWriter.Null, TextWriter.Null));

        // A key entry that tries to climb out of the keys folder.
        var climbing = Path.Combine(_root, "climbing.zip");
        File.Copy(MakeBackup(Path.Combine(_root, "made"), rows: 1), climbing);
        using (var zip = ZipFile.Open(climbing, ZipArchiveMode.Update))
        {
            zip.CreateEntry("keys/../../outside.xml");
        }

        Assert.Equal(1, BackupRestore.Run(["restore", climbing], data, Start, TextWriter.Null, TextWriter.Null));
        Assert.Equal(64, BackupRestore.Run(["restore"], data, Start, TextWriter.Null, TextWriter.Null));

        Assert.Equal("current", File.ReadAllText(Path.Combine(data, "devdash.db")));
        Assert.Equal(["devdash.db"], Directory.GetFileSystemEntries(data).Select(Path.GetFileName));
        Assert.False(File.Exists(Path.Combine(_root, "outside.xml")));
    }

    [Fact]
    public async Task Old_backups_are_removed_beyond_the_number_kept_and_one_is_due_once_a_day()
    {
        var clock = new Clock(Start);
        using var hub = Hub(Path.Combine(_root, "data"), clock, keep: 2);
        var backups = Backups(hub);
        Assert.True(backups.IsDue(clock.Now, TimeZoneInfo.Utc));

        var made = new List<string>();
        for (var i = 0; i < 3; i++)
        {
            made.Add((await backups.CreateAsync("test")).File!.Name);
            clock.Now += TimeSpan.FromSeconds(1);
        }

        Assert.Equal(made.Skip(1).Reverse(), backups.List().Select(b => b.Name));
        Assert.False(backups.IsDue(clock.Now, TimeZoneInfo.Utc));
        Assert.True(backups.IsDue(clock.Now.AddDays(1), TimeZoneInfo.Utc));

        // Two in the same second get different names.
        var first = (await backups.CreateAsync("test")).File!.Name;
        var second = (await backups.CreateAsync("test")).File!.Name;
        Assert.NotEqual(first, second);
        Assert.True(BackupService.IsBackupName(second));
    }

    [Fact]
    public async Task A_failed_backup_is_recorded_retried_after_an_hour_and_alerts()
    {
        var clock = new Clock(Start);
        var data = Path.Combine(_root, "data");
        using var hub = Hub(data, clock);
        hub.Settings["Hub:Backup:Directory"] = Path.Combine(data, "not-a-folder");
        var backups = Backups(hub);
        File.WriteAllText(Path.Combine(data, "not-a-folder"), "a file where the folder should be");

        var (file, error) = await backups.CreateAsync("daily");

        Assert.Null(file);
        Assert.NotNull(error);
        Assert.Equal(error, backups.Status.LastError);
        Assert.False(backups.IsDue(clock.Now.AddMinutes(30), TimeZoneInfo.Utc));
        Assert.True(backups.IsDue(clock.Now.AddMinutes(60), TimeZoneInfo.Utc));

        var alert = AlertEvaluator.BackupFailed(new AlertInputs { Backup = backups.Status, BackupsEnabled = true }, clock.Now);
        Assert.Equal("Hub backup failed", alert!.Title);
        Assert.Contains(error!, alert.Body);
    }

    [Fact]
    public void Backups_that_stop_working_and_a_full_disk_alert()
    {
        var now = Start;
        var upLongAgo = now.AddDays(-10);

        // Never made one, three days after the hub started; made one yesterday; made one three days ago.
        Assert.NotNull(AlertEvaluator.BackupFailed(new AlertInputs { Backup = new BackupStatus(), BackupsEnabled = true, HubUpSince = upLongAgo }, now));
        Assert.Null(AlertEvaluator.BackupFailed(new AlertInputs { Backup = new BackupStatus(), BackupsEnabled = true, HubUpSince = now.AddHours(-3) }, now));
        Assert.Null(AlertEvaluator.BackupFailed(new AlertInputs { Backup = new BackupStatus { LastSuccessAt = now.AddDays(-1) }, BackupsEnabled = true, HubUpSince = upLongAgo }, now));
        Assert.NotNull(AlertEvaluator.BackupFailed(new AlertInputs { Backup = new BackupStatus { LastSuccessAt = now.AddDays(-3) }, BackupsEnabled = true, HubUpSince = upLongAgo }, now));
        Assert.Null(AlertEvaluator.BackupFailed(new AlertInputs { Backup = new BackupStatus { LastSuccessAt = now.AddDays(-3) }, BackupsEnabled = false, HubUpSince = upLongAgo }, now));

        const long Gb = 1024L * 1024 * 1024;
        var low = AlertEvaluator.HubDiskLow(new AlertInputs { HubDisk = new DiskSpace(Gb, 100 * Gb) }, new HubDiskTriggerOptions());
        Assert.Equal("Hub disk low: 1 GB free", low!.Title);
        Assert.Equal("machines#backups", low.Path);
        Assert.Null(AlertEvaluator.HubDiskLow(new AlertInputs { HubDisk = new DiskSpace(3 * Gb, 100 * Gb) }, new HubDiskTriggerOptions()));
        Assert.Null(AlertEvaluator.HubDiskLow(new AlertInputs(), new HubDiskTriggerOptions()));

        // Both are in the trigger list, on by default.
        var triggers = new AlertTriggerOptions();
        Assert.True(triggers.HubDiskLow.Enabled && triggers.BackupFailed.Enabled);
        Assert.Contains(AlertEvaluator.Evaluate(new AlertInputs { HubDisk = new DiskSpace(Gb, 100 * Gb) }, triggers, now), a => a.Trigger == AlertTriggers.HubDiskLow);
    }

    [Fact]
    public async Task A_backup_downloads_for_a_signed_in_user_by_its_exact_name_only()
    {
        using var hub = Hub(Path.Combine(_root, "data"));
        var (file, _) = await Backups(hub).CreateAsync("test");
        var browser = hub.CreateClient();

        var response = await browser.GetAsync($"/backups/{file!.Name}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/zip", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(file.Bytes, (await response.Content.ReadAsByteArrayAsync()).Length);

        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/backups/devdash-backup-20200101-000000.zip")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/backups/status.json")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await browser.GetAsync("/backups/..%2Fdevdash.db")).StatusCode);

        var page = WebUtility.HtmlDecode(await browser.GetStringAsync("/machines"));
        Assert.Contains("Hub backups", page);
        Assert.Contains($"href=\"backups/{file.Name}\"", page);
    }

    [Fact]
    public async Task The_daily_pass_backs_up_once_a_day_and_keeps_the_write_ahead_log_small()
    {
        var clock = new Clock(Start);
        var data = Path.Combine(_root, "data");
        var database = Path.Combine(data, "devdash.db");
        using var hub = Hub(data, clock, databaseFile: database);
        await hub.IssueKeyAsync("laptop");
        await using (var db = await hub.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal("wal", (await db.Database.SqlQueryRaw<string>("SELECT journal_mode AS Value FROM pragma_journal_mode").SingleAsync()).ToLowerInvariant());
        }

        var worker = ActivatorUtilities.CreateInstance<MaintenanceWorker>(hub.Services);
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Single(Backups(hub).List());
        Assert.Equal(0, new FileInfo(database + "-wal").Exists ? new FileInfo(database + "-wal").Length : 0);

        clock.Now += TimeSpan.FromHours(1);
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Single(Backups(hub).List());

        clock.Now += TimeSpan.FromDays(1);
        await worker.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, Backups(hub).List().Count);
    }

    /// <summary>A backup zip with a small database of <paramref name="rows"/> rows and one key, as the hub would make it.</summary>
    private static string MakeBackup(string folder, int rows)
    {
        Directory.CreateDirectory(folder);
        var database = Path.Combine(folder, "devdash.db");
        if (File.Exists(database))
        {
            File.Delete(database);
        }

        using (var connection = new SqliteConnection($"Data Source={database};Pooling=False"))
        {
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandText = "CREATE TABLE t (id INTEGER); " + string.Concat(Enumerable.Range(0, rows).Select(i => $"INSERT INTO t VALUES ({i});"));
            command.ExecuteNonQuery();
        }

        var zip = Path.Combine(folder, $"devdash-backup-20261208-0300{rows:00}.zip");
        if (File.Exists(zip))
        {
            File.Delete(zip);
        }

        using (var archive = ZipFile.Open(zip, ZipArchiveMode.Create))
        {
            archive.CreateEntryFromFile(database, "devdash.db");
            using var writer = new StreamWriter(archive.CreateEntry("keys/key-new.xml").Open());
            writer.Write("<key/>");
        }

        return zip;
    }

    private static long Count(string database)
    {
        using var connection = new SqliteConnection($"Data Source={database};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM t";
        return (long)command.ExecuteScalar()!;
    }
}
