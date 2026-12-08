using System.Net;
using System.Text.Json;
using DevDash.Contracts;
using DevDash.Hub.Alerts;
using DevDash.Hub.Data;
using DevDash.Hub.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// Alerts that must still arrive after a bad spell: every channel down for hours, quiet hours longer than the
/// failed-action window, and T3 Code not answering for a while (which must not send the same alert twice).
/// </summary>
public class AlertRecoveryTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 20, 12, 0, 0, TimeSpan.Zero);

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static (HubFactory Factory, Clock Clock) Hub(params (string Key, string? Value)[] settings)
    {
        var clock = new Clock(Start);
        var factory = new HubFactory { Time = clock };
        factory.Settings["Hub:PublicUrl"] = "https://hub.example.test";
        factory.Settings["Hub:Alerts:TimeZone"] = "UTC";
        factory.Settings["Hub:Alerts:Channels:Ntfy:Enabled"] = "true";
        factory.Settings["Hub:Alerts:Channels:Ntfy:Server"] = "https://ntfy.example.test";
        factory.Settings["Hub:Alerts:Channels:Ntfy:Topic"] = "topic-for-tests";
        factory.Settings["Hub:Alerts:Triggers:MachineOffline:Enabled"] = "false";
        foreach (var (key, value) in settings)
        {
            factory.Settings[key] = value;
        }

        return (factory, clock);
    }

    private static AlertService Service(HubFactory factory) => factory.Services.GetRequiredService<AlertService>();

    private static List<string> Titles(HubFactory factory)
    {
        lock (factory.AlertRequests)
        {
            return factory.AlertRequests.Select(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("title").GetString()!).ToList();
        }
    }

    [Fact]
    public async Task An_alert_is_still_sent_after_every_channel_was_down_for_hours()
    {
        var (factory, clock) = Hub();
        using var _ = factory;
        factory.AlertResponder = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var now = clock.Now;
        await factory.Services.GetRequiredService<SnapshotStore>().IngestAsync(AlertEvaluationTests.Snapshot("laptop", now, AlertEvaluationTests.Repo("widget", now, unpushedDays: 5)));

        // Down all afternoon: well past the eight attempts that used to be the end of it.
        for (var i = 0; i < 12; i++)
        {
            await Service(factory).EvaluateAsync();
            clock.Now += TimeSpan.FromMinutes(61);
        }

        var open = Assert.Single(await Service(factory).OpenAsync());
        Assert.Null(open.LastNotifiedAt);
        Assert.True(open.Attempts >= AlertPlanner.MaxAttempts);

        // Back: within the hour it goes out, once.
        factory.AlertResponder = null;
        Assert.Equal(1, (await Service(factory).EvaluateAsync()).Sent);
        Assert.Equal(0, (await Service(factory).EvaluateAsync()).Sent);
    }

    [Fact]
    public async Task A_test_message_that_gets_through_sends_what_was_waiting_at_the_next_look()
    {
        var (factory, clock) = Hub();
        using var _ = factory;
        factory.AlertResponder = (_, _) => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable);
        var now = clock.Now;
        await factory.Services.GetRequiredService<SnapshotStore>().IngestAsync(AlertEvaluationTests.Snapshot("laptop", now, AlertEvaluationTests.Repo("widget", now, unpushedDays: 5)));
        for (var i = 0; i < 10; i++)
        {
            await Service(factory).EvaluateAsync();
            clock.Now += TimeSpan.FromMinutes(61);
        }

        factory.AlertResponder = null;
        clock.Now += TimeSpan.FromMinutes(-50); // ten minutes after the last failed attempt: not due yet
        Assert.Equal(0, (await Service(factory).EvaluateAsync()).Sent);

        Assert.True((await Service(factory).SendTestAsync(AlertChannels.Ntfy)).Ok);
        Assert.Equal(0, Assert.Single(await Service(factory).OpenAsync()).Attempts);
        Assert.Equal(1, (await Service(factory).EvaluateAsync()).Sent);
    }

    [Fact]
    public async Task A_failed_action_held_through_long_quiet_hours_is_still_sent_once()
    {
        var (factory, clock) = Hub(
            ("Hub:Alerts:QuietHours:Enabled", "true"), ("Hub:Alerts:QuietHours:Start", "20:00"), ("Hub:Alerts:QuietHours:End", "08:00"),
            ("Hub:Alerts:Triggers:AtRisk:Enabled", "false"));
        using var _ = factory;
        clock.Now = new DateTimeOffset(2026, 11, 20, 21, 0, 0, TimeSpan.Zero);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync())
        {
            db.AgentActions.Add(new AgentActionEntity
            {
                MachineId = "laptop", MachineName = "laptop-host", Kind = AgentActionKind.Fetch, CommandLine = "git -C '/dev/widget' fetch --all --prune",
                RepoPath = "/dev/widget", QueuedBy = "me", Status = AgentActionStatus.Failed, QueuedAt = clock.Now, ExpiresAt = clock.Now, CompletedAt = clock.Now, Output = "fatal: could not read from remote",
            });
            await db.SaveChangesAsync();
        }

        var night = await Service(factory).EvaluateAsync();
        Assert.Equal((1, 0, 1), (night.Active, night.Sent, night.Held));

        // Eleven hours later, long past the two-hour window: the morning still gets it, once.
        clock.Now = new DateTimeOffset(2026, 11, 21, 8, 0, 0, TimeSpan.Zero);
        Assert.Equal(1, (await Service(factory).EvaluateAsync()).Sent);
        Assert.Contains("Action failed on laptop-host", Assert.Single(Titles(factory)));
        clock.Now += TimeSpan.FromMinutes(5);
        Assert.Equal(0, (await Service(factory).EvaluateAsync()).Sent);
        Assert.Single(Titles(factory));
    }

    [Fact]
    public async Task T3_alerts_are_not_sent_again_after_T3_Code_stops_answering_for_a_while()
    {
        var (factory, clock) = Hub(
            ("Hub:Alerts:Triggers:AtRisk:Enabled", "false"),
            ("Hub:Alerts:Triggers:T3NeedsInput:Enabled", "true"), ("Hub:Alerts:Triggers:T3Done:Enabled", "true"));
        using var _ = factory;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync())
        {
            db.T3Threads.Add(new T3ThreadEntity { MachineId = "laptop", MachineName = "laptop-host", RepoKey = "github.com/acme/widget", RepoPath = "/dev/widget", ThreadId = "thread-1", Title = "Fix login", Status = T3StartStatus.Started, QueuedAt = clock.Now });
            await db.SaveChangesAsync();
        }

        async Task ReportAsync(T3Thread? thread)
        {
            var snapshot = AlertEvaluationTests.Snapshot("laptop", clock.Now, AlertEvaluationTests.Repo("widget", clock.Now) with
            {
                T3 = thread is null ? null : new T3Project { ProjectId = "p", Threads = [thread] },
            });
            // While T3 Code does not answer, the agent leaves its threads out and says why.
            snapshot = snapshot with { Machine = snapshot.Machine with { T3 = thread is null ? new T3Info { Available = true, Problem = "T3 Code did not answer; is the app running?" } : new T3Info { Available = true } } };
            await factory.Services.GetRequiredService<SnapshotStore>().IngestAsync(snapshot);
        }

        var waiting = new T3Thread { Id = "thread-1", Title = "Fix login", Status = "running", PendingRequests = 1 };
        await ReportAsync(waiting);
        Assert.Equal(1, (await Service(factory).EvaluateAsync()).Sent);

        // T3 Code is closed for an hour, then opened again with the question still waiting: no second alert.
        clock.Now += TimeSpan.FromMinutes(30);
        await ReportAsync(null);
        Assert.Equal(0, (await Service(factory).EvaluateAsync()).Cleared);
        clock.Now += TimeSpan.FromMinutes(30);
        await ReportAsync(waiting);
        Assert.Equal(0, (await Service(factory).EvaluateAsync()).Sent);

        // Answered, and it settles: "done" goes once, and stays sent through another T3 outage.
        clock.Now += TimeSpan.FromMinutes(10);
        var done = waiting with { PendingRequests = 0, Settled = true };
        await ReportAsync(done);
        Assert.Equal(1, (await Service(factory).EvaluateAsync()).Sent);
        clock.Now += TimeSpan.FromMinutes(10);
        await ReportAsync(null);
        await Service(factory).EvaluateAsync();
        clock.Now += TimeSpan.FromMinutes(10);
        await ReportAsync(done);
        Assert.Equal(0, (await Service(factory).EvaluateAsync()).Sent);

        Assert.Equal(["T3 thread needs input: Fix login", "T3 thread settled: Fix login"], Titles(factory));
    }
}
