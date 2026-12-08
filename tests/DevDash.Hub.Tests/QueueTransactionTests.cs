using System.Net.Http.Json;
using DevDash.Contracts;
using DevDash.Hub.Data;
using DevDash.Hub.Services;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// An action and the records that go with it (a T3 thread, an issue's start, a tombstone) are written in one
/// transaction, and the agent is woken only after it commits (§26). On a database file in write-ahead-log mode, as in
/// production, so another connection can look while the transaction is open.
/// </summary>
public sealed class QueueTransactionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("devdash-queue-").FullName;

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

    private async Task<HubFactory> HubAsync()
    {
        var hub = new HubFactory { DatabaseFile = Path.Combine(_root, "devdash.db") };
        hub.Settings["Hub:DataDirectory"] = _root;
        hub.Settings["Hub:Actions:Enabled"] = "true";
        var agent = hub.CreateAgentClient(await hub.IssueKeyAsync("mac", "mac"));
        var snapshot = HubFactory.Snapshot("mac", hub.Services.GetRequiredService<TimeProvider>().GetUtcNow(), actions: true);
        (await agent.PostAsync("/api/v1/snapshots", JsonContent.Create(snapshot, options: SnapshotSchema.JsonOptions))).EnsureSuccessStatusCode();
        return hub;
    }

    private static async Task<int> CountActionsAsync(HubFactory hub)
    {
        await using var db = await hub.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync();
        return await db.AgentActions.CountAsync();
    }

    [Fact]
    public async Task What_goes_with_an_action_is_written_with_it_and_the_agent_is_woken_after()
    {
        using var hub = await HubAsync();
        var queue = hub.Services.GetRequiredService<ActionQueue>();
        var woken = hub.Services.GetRequiredService<ActionSignals>().Next("mac");
        var seenOutside = -1;
        var wokenInside = true;

        var outcome = await queue.QueueAsync("mac", AgentAction.Fetch("/dev/widget"), "me", finding: null, async (db, entity, ct) =>
        {
            // Inside the transaction: the row has an id, but nobody else can see it yet, and the agent is not woken.
            Assert.True(entity.Id > 0);
            seenOutside = await CountActionsAsync(hub);
            wokenInside = woken.IsCompleted;
            db.FindingStates.Add(new FindingStateEntity { Fingerprint = $"with-{entity.Id}", Status = FindingStatus.Dismissed });
        });

        Assert.Null(outcome.Error);
        Assert.Equal(0, seenOutside);
        Assert.False(wokenInside);
        Assert.True(woken.IsCompleted);
        Assert.Equal(1, await CountActionsAsync(hub));
        await using var after = await hub.Services.GetRequiredService<IDbContextFactory<DevDashDbContext>>().CreateDbContextAsync();
        Assert.True(await after.FindingStates.AnyAsync(s => s.Fingerprint == $"with-{outcome.Action!.Id}"));
    }

    [Fact]
    public async Task When_recording_what_goes_with_it_fails_the_action_is_not_queued_either()
    {
        using var hub = await HubAsync();
        var queue = hub.Services.GetRequiredService<ActionQueue>();
        var woken = hub.Services.GetRequiredService<ActionSignals>().Next("mac");

        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.QueueAsync("mac", AgentAction.Fetch("/dev/widget"), "me", finding: null,
            (_, _, _) => throw new InvalidOperationException("the disk is full")));

        Assert.Equal(0, await CountActionsAsync(hub));
        Assert.False(woken.IsCompleted);
        Assert.Empty(await queue.ClaimAsync("mac"));

        // And the queue still works afterwards: the failed transaction was rolled back, not left open.
        Assert.Null((await queue.QueueAsync("mac", AgentAction.Fetch("/dev/widget"), "me")).Error);
        Assert.Single(await queue.ClaimAsync("mac"));
    }
}
