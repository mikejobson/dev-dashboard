using System.Net.Http.Json;
using DevDash.Contracts;
using DevDash.Hub.Data;
using DevDash.Hub.GitHub;
using DevDash.Hub.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// The daily pruning of the small tables (§26): only rows that no longer change any page or rule go, and a row
/// that still might is kept.
/// </summary>
public class PruningTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 8, 3, 0, 0, TimeSpan.Zero);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => Now;

        public override TimeZoneInfo LocalTimeZone => TimeZoneInfo.Utc;
    }

    private static async Task<HubFactory> HubAsync()
    {
        var hub = new HubFactory { Time = new Clock() };
        var agent = hub.CreateAgentClient(await hub.IssueKeyAsync("laptop", "laptop"));
        (await agent.PostAsync("/api/v1/snapshots", JsonContent.Create(HubFactory.Snapshot("laptop", Now), options: SnapshotSchema.JsonOptions))).EnsureSuccessStatusCode();
        return hub;
    }

    private static async Task<DevDashDbContext> DbAsync(HubFactory hub) =>
        await hub.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync();

    [Fact]
    public async Task Finding_decisions_go_once_they_no_longer_matter()
    {
        using var hub = await HubAsync();
        var current = (await hub.Services.GetRequiredService<FindingsService>().GetAsync()).First().Finding.Fingerprint;
        await using (var db = await DbAsync(hub))
        {
            FindingStateEntity State(string fingerprint, FindingStatus status, double daysAgo, double? untilDaysAgo = null) =>
                new() { Fingerprint = fingerprint, Status = status, UpdatedAt = Now.AddDays(-daysAgo), SnoozedUntil = untilDaysAgo is { } d ? Now.AddDays(-d) : null };
            db.FindingStates.AddRange(
                State(current, FindingStatus.Dismissed, 200),          // still a finding: kept however old
                State("gone-old", FindingStatus.Dismissed, 100),       // gone, dismissed long ago: removed
                State("gone-recent", FindingStatus.Dismissed, 10),     // gone, but recent: kept (it may come back)
                State("snooze-long-over", FindingStatus.Snoozed, 30, untilDaysAgo: 8), // removed
                State("snooze-just-over", FindingStatus.Snoozed, 30, untilDaysAgo: 2), // kept
                State("snooze-running", FindingStatus.Snoozed, 30, untilDaysAgo: -5)); // kept
            await db.SaveChangesAsync();
        }

        var result = await hub.Services.GetRequiredService<HubPruning>().PruneAsync();

        Assert.Equal(new PruneResult(2, 0, 0), result);
        await using var after = await DbAsync(hub);
        Assert.Equal(new[] { current, "gone-recent", "snooze-just-over", "snooze-running" }.Order(), (await after.FindingStates.Select(s => s.Fingerprint).ToListAsync()).Order());
    }

    [Fact]
    public async Task Issue_rows_go_only_for_issues_known_to_be_closed()
    {
        using var hub = await HubAsync();
        static TrackedIssue Open(int number) => new() { RepoKey = "github.com/acme/widget", Repo = "acme/widget", Number = number };
        await hub.Services.GetRequiredService<IssueStore>().SetAsync(new IssueSnapshot
        {
            PolledAt = Now,
            Repos = new Dictionary<string, RepoIssues>
            {
                ["github.com/acme/widget"] = new() { RepoKey = "github.com/acme/widget", Repo = "acme/widget", Issues = [Open(1)] },
                ["github.com/acme/broken"] = new() { RepoKey = "github.com/acme/broken", Repo = "acme/broken", Error = "GitHub returned 500" },
            },
        });
        await using (var db = await DbAsync(hub))
        {
            IssueThreadEntity Row(string repo, int number, double daysAgo, int? actionId = null) =>
                new() { Repo = repo, Number = number, ActionId = actionId, CreatedAt = Now.AddDays(-daysAgo), UpdatedAt = Now.AddDays(-daysAgo) };
            db.IssueThreads.AddRange(
                Row("github.com/acme/widget", 1, 400),                // still open: kept
                Row("github.com/acme/widget", 2, 40),                 // closed, long untouched: removed
                Row("github.com/acme/widget", 3, 10),                 // closed recently: kept
                Row("github.com/acme/widget", 4, 40, actionId: 7),    // started a thread: kept longer
                Row("github.com/acme/widget", 5, 200, actionId: 8),   // ... but not for ever: removed
                Row("github.com/acme/broken", 9, 400),                // its repo could not be read: kept
                Row("github.com/acme/elsewhere", 1, 400));            // a repo no longer polled: kept
            await db.SaveChangesAsync();
        }

        var result = await hub.Services.GetRequiredService<HubPruning>().PruneAsync();

        Assert.Equal(2, result.IssueThreads);
        await using var after = await DbAsync(hub);
        Assert.Equal(["acme/broken#9", "acme/elsewhere#1", "acme/widget#1", "acme/widget#3", "acme/widget#4"],
            (await after.IssueThreads.ToListAsync()).Select(t => $"{t.Repo["github.com/".Length..]}#{t.Number}").Order());
    }

    [Fact]
    public async Task Removed_project_rows_go_once_hidden_or_long_unconfirmed()
    {
        using var hub = await HubAsync();
        await using (var db = await DbAsync(hub))
        {
            AgentActionEntity Action(AgentActionStatus status, double? completedDaysAgo) => new()
            {
                MachineId = "laptop", Kind = AgentActionKind.RemoveProject, Status = status, QueuedAt = Now.AddDays(-10), ExpiresAt = Now.AddDays(-9),
                CompletedAt = completedDaysAgo is { } d ? Now.AddDays(-d) : null,
            };
            var failedLongAgo = Action(AgentActionStatus.Failed, 8);
            var failedRecently = Action(AgentActionStatus.Failed, 2);
            var running = Action(AgentActionStatus.Claimed, null);
            db.AgentActions.AddRange(failedLongAgo, failedRecently, running);
            await db.SaveChangesAsync();

            RemovedProjectEntity Row(string name, string path, int actionId, bool removed = true, string? kind = null, double queuedDaysAgo = 10) => new()
            {
                MachineId = "laptop", Name = name, Path = path, ActionId = actionId, Kind = kind, QueuedAt = Now.AddDays(-queuedDaysAgo),
                RemovedAt = removed ? Now.AddDays(-queuedDaysAgo) : null,
            };
            db.RemovedProjects.AddRange(
                Row("back-on-disk", "/dev/widget", 0),                                     // the folder is back: hidden already, removed
                Row("still-gone", "/dev/gone", 0),                                         // kept
                Row("archived", "/dev/widget", 0, kind: RemovedProjectKinds.Archived),     // the archive is still listed: kept
                Row("failed-long-ago", "/dev/a", failedLongAgo.Id, removed: false),       // removed
                Row("failed-recently", "/dev/b", failedRecently.Id, removed: false),      // kept
                Row("still-running", "/dev/c", running.Id, removed: false),               // kept
                Row("action-trimmed", "/dev/d", 999_999, removed: false, queuedDaysAgo: 8)); // removed
            await db.SaveChangesAsync();
        }

        var result = await hub.Services.GetRequiredService<HubPruning>().PruneAsync();

        Assert.Equal(3, result.Tombstones);
        await using var after = await DbAsync(hub);
        Assert.Equal(["archived", "failed-recently", "still-gone", "still-running"], (await after.RemovedProjects.Select(r => r.Name).ToListAsync()).Order());
    }

    [Fact]
    public async Task Action_buttons_do_not_load_T3_prompts_and_are_not_crowded_out_by_them()
    {
        using var hub = await HubAsync();
        await using (var db = await DbAsync(hub))
        {
            // 250 T3 starts with long prompts after the push: they used to fill the newest 200 and hide it.
            db.AgentActions.Add(new AgentActionEntity { MachineId = "laptop", MachineName = "laptop-host", Kind = AgentActionKind.Push, ActionJson = "push-json", CommandLine = "git push", QueuedBy = "me", Status = AgentActionStatus.Queued, QueuedAt = Now });
            await db.SaveChangesAsync();
            db.AgentActions.AddRange(Enumerable.Range(0, 250).Select(i => new AgentActionEntity
            {
                MachineId = "laptop", Kind = AgentActionKind.StartT3Thread, ActionJson = $"t3-{i}-" + new string('p', 2000), CommandLine = "a prompt", Status = AgentActionStatus.Queued, QueuedAt = Now,
            }));
            await db.SaveChangesAsync();
        }

        var shown = await hub.Services.GetRequiredService<ActionQueue>().ShownOnFindingsAsync();

        var row = Assert.Single(shown).Value;
        Assert.Equal(("laptop", "push-json", "laptop-host", "me", AgentActionStatus.Queued), (row.MachineId, row.ActionJson, row.MachineName, row.QueuedBy, row.Status));
    }
}
