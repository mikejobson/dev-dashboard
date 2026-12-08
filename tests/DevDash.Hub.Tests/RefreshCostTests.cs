using Bunit;
using DevDash.Hub.Components.Pages;
using DevDash.Hub.Components.Shared;
using DevDash.Hub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// While a refresh counts up ("Refreshed 3 s ago") only its button is drawn again each second, not the page; the
/// branch map is built only when what it shows changes; and opening a page loads it once (PLAN.md §30).
/// </summary>
public sealed class RefreshCostTests : IDisposable
{
    private readonly ComponentHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public void A_live_refresh_button_counts_on_its_own()
    {
        var reads = 0;
        var cut = _host.Context.Render<RefreshButton>(p => p
            .Add(b => b.Availability, new RefreshAvailability(true, null))
            .Add(b => b.Live, () =>
            {
                reads++;
                return new RefreshStatus(RefreshPhase.Refreshing, $"Refreshing on mac… ({reads})");
            }));
        var first = cut.Find(".refresh-status").TextContent;

        cut.WaitForAssertion(() => Assert.NotEqual(first, cut.Find(".refresh-status").TextContent), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void A_button_given_a_fixed_status_has_no_timer()
    {
        var cut = _host.Context.Render<RefreshButton>(p => p
            .Add(b => b.Availability, new RefreshAvailability(true, null))
            .Add(b => b.Status, new RefreshStatus(RefreshPhase.Refreshing, "Refreshing on mac…")));

        Assert.False(cut.Instance.Ticking);
    }

    [Fact]
    public void A_finished_refresh_stops_counting_after_a_minute()
    {
        var at = DateTimeOffset.UtcNow;
        var cut = _host.Context.Render<RefreshButton>(p => p
            .Add(b => b.Availability, new RefreshAvailability(true, null))
            .Add(b => b.Live, () => new RefreshStatus(RefreshPhase.Done, "Refreshed", null, at)));
        Assert.True(cut.Instance.Ticking);

        at = DateTimeOffset.UtcNow.AddMinutes(-2);

        Assert.False(cut.Instance.Ticking);
    }

    [Fact]
    public async Task The_branch_map_is_built_again_only_when_what_it_shows_changes()
    {
        await _host.ReportAsync(HubFactory.Snapshot("mac"));
        var row = (await _host.Get<RepoCatalog>().FindAsync("github.com/acme/widget"))!;
        var cut = _host.Context.Render<BranchMapView>(p => p.Add(m => m.Clones, row.Clones).Add(m => m.Now, DateTimeOffset.UtcNow));
        Assert.Equal(1, cut.Instance.Builds);

        cut.Render(p => p.Add(m => m.Now, DateTimeOffset.UtcNow.AddSeconds(1)));
        cut.Render(p => p.Add(m => m.Now, DateTimeOffset.UtcNow.AddSeconds(2)));
        Assert.Equal(1, cut.Instance.Builds);

        cut.Render(p => p.Add(m => m.Clones, row.Clones.ToList()));
        Assert.Equal(2, cut.Instance.Builds);
    }

    [Fact]
    public async Task Opening_the_repo_page_loads_it_once()
    {
        await _host.ReportAsync(HubFactory.Snapshot("mac"));
        _host.Context.Services.GetRequiredService<NavigationManager>().NavigateTo("repo?key=github.com%2Facme%2Fwidget");

        var cut = _host.Context.Render<RepoDetail>();

        Assert.Equal(1, cut.Instance.Loads);
        Assert.Equal(1, cut.FindComponent<BranchMapView>().Instance.Builds);

        // Another repo, or the same one asked for again, is a change of address: only a different repo loads.
        _host.Context.Services.GetRequiredService<NavigationManager>().NavigateTo("repo?key=github.com%2Facme%2Fwidget&ask=nothing");
        Assert.Equal(1, cut.Instance.Loads);
        _host.Context.Services.GetRequiredService<NavigationManager>().NavigateTo("repo?key=github.com%2Facme%2Fgadget");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.Loads));
    }

    [Fact]
    public void Opening_where_i_left_off_loads_it_once_and_again_for_other_days()
    {
        _host.Context.Services.GetRequiredService<NavigationManager>().NavigateTo("left-off");

        var cut = _host.Context.Render<WhereILeftOff>();

        Assert.Equal(1, cut.Instance.Loads);
        _host.Context.Services.GetRequiredService<NavigationManager>().NavigateTo("left-off?days=30");
        cut.WaitForAssertion(() => Assert.Equal(2, cut.Instance.Loads));
    }

    [Theory]
    [InlineData("Components/Pages/RepoDetail.razor", "_loadedKey")]
    [InlineData("Components/Pages/WhereILeftOff.razor", "_loadedFor")]
    public void A_page_loads_again_only_when_what_it_shows_changes(string file, string field)
    {
        var source = File.ReadAllText(Path.Combine(ModalTests.RepoRoot(), "src", "DevDash.Hub", file));
        var onParameters = source[source.IndexOf("protected override async Task OnParametersSetAsync()", StringComparison.Ordinal)..];
        onParameters = onParameters[..onParameters.IndexOf("protected override async Task LoadAsync()", StringComparison.Ordinal)];

        Assert.Contains(field, onParameters);
        Assert.DoesNotContain("TickWhile", source[..source.Length]);
    }
}
