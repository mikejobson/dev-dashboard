using System.Net.Http.Json;
using DevDash.Contracts;
using DevDash.Hub.Components;
using DevDash.Hub.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// A machine that has stopped reporting is shown as its last scan, and the pages say so in words beside its name
/// ("offline · seen 3d ago"), not only with a grey dot (PLAN.md §30).
/// </summary>
public sealed class OfflineMachineTests
{
    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(HubFactory Factory, Clock Clock)> ReportedAsync()
    {
        var clock = new Clock(DateTimeOffset.UtcNow);
        var factory = new HubFactory { Time = clock };
        var agent = factory.CreateAgentClient(await factory.IssueKeyAsync());
        var response = await agent.PostAsync("/api/v1/snapshots", JsonContent.Create(HubFactory.Snapshot("mac", clock.Now), options: SnapshotSchema.JsonOptions));
        response.EnsureSuccessStatusCode();
        return (factory, clock);
    }

    /// <summary>The page as text: the renderer writes "·" as an entity.</summary>
    private static async Task<string> PageAsync(HttpClient client, string page) => System.Net.WebUtility.HtmlDecode(await client.GetStringAsync(page));

    [Theory]
    [InlineData("/safety")]
    [InlineData("/cleanup?view=repo")]
    [InlineData("/cleanup?q=widget")]
    [InlineData("/repo?key=github.com%2Facme%2Fwidget")]
    public async Task A_machine_off_for_days_is_labelled_where_its_data_is_shown(string page)
    {
        var (factory, clock) = await ReportedAsync();
        using var _ = factory;
        var client = factory.CreateClient();

        Assert.DoesNotContain("offline · seen", await PageAsync(client, page));

        clock.Now = clock.Now.AddDays(3);
        var html = await PageAsync(client, page);

        Assert.Contains("offline · seen 3d ago", html);
        Assert.Contains("class=\"chip muted offline-note\"", html);
    }

    [Fact]
    public async Task The_overview_tiles_say_how_much_comes_from_offline_machines()
    {
        var (factory, clock) = await ReportedAsync();
        using var _ = factory;
        var client = factory.CreateClient();

        Assert.DoesNotContain("from offline machines", await PageAsync(client, "/"));

        clock.Now = clock.Now.AddDays(3);
        var html = await PageAsync(client, "/");

        // The widget clone has uncommitted changes, unpushed commits and findings, all from a scan three days old.
        Assert.Contains("1 from offline machines", html);
        Assert.Contains("Offline · last seen 3d ago", html);
    }

    [Fact]
    public async Task The_words_are_null_for_an_online_machine()
    {
        var (factory, clock) = await ReportedAsync();
        using var _ = factory;
        var snapshots = factory.Services.GetRequiredService<SnapshotStore>();
        var machine = snapshots.Get("mac")!;

        Assert.Null(Presence.Offline(snapshots, machine, clock.Now));
        Assert.Equal("", Presence.RowClass(snapshots, machine));

        clock.Now = clock.Now.AddHours(5);

        Assert.Equal("offline · seen 5h ago", Presence.Offline(snapshots, "mac", clock.Now));
        Assert.Equal("offline", Presence.RowClass(snapshots, machine));
        Assert.Null(Presence.Offline(snapshots, "no-such-machine", clock.Now));
    }
}
