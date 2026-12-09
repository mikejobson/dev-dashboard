using Bunit;
using DevDash.Contracts;
using DevDash.Hub.Components.Shared;
using DevDash.Hub.Services;

namespace DevDash.Hub.Tests;

/// <summary>
/// On a phone or from the keyboard a tooltip cannot be read, so a blocked button says why beside it when it is
/// clicked or tapped, and a failed chip opens what the agent reported (PLAN.md §30).
/// </summary>
public sealed class TouchAndKeyboardTests : IDisposable
{
    private readonly ComponentHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task A_blocked_action_button_says_why_beside_it_and_a_second_tap_hides_it()
    {
        await _host.ReportAsync(HubFactory.Snapshot("mac", actions: false));
        var cut = _host.Context.Render<ActionButton>(p => p
            .Add(b => b.Machine, _host.Get<SnapshotStore>().Get("mac")!)
            .Add(b => b.Action, AgentAction.Fetch("/dev/widget"))
            .Add(b => b.Label, "Fetch"));
        var button = cut.Find("button");
        Assert.Equal("true", button.GetAttribute("aria-disabled"));
        Assert.Empty(cut.FindAll(".why-not"));

        button.Click();

        var why = cut.Find(".why-not");
        Assert.Equal("status", why.GetAttribute("role"));
        Assert.Equal(button.GetAttribute("title"), why.TextContent);
        Assert.Empty(cut.FindAll("[role=dialog]"));

        cut.Find("button").Click();
        Assert.Empty(cut.FindAll(".why-not"));
    }

    [Fact]
    public void A_blocked_refresh_says_why_but_one_on_its_way_does_not()
    {
        var blocked = _host.Context.Render<RefreshButton>(p => p.Add(b => b.Availability, new RefreshAvailability(false, "The machine is offline.")));
        blocked.Find("button").Click();
        Assert.Equal("The machine is offline.", blocked.Find(".why-not").TextContent);

        var running = _host.Context.Render<RefreshButton>(p => p
            .Add(b => b.Availability, new RefreshAvailability(true, null))
            .Add(b => b.Status, new RefreshStatus(RefreshPhase.Refreshing, "Refreshing on mac…")));
        running.Find("button").Click();
        Assert.Empty(running.FindAll(".why-not"));
    }

    [Fact]
    public void A_failed_chip_opens_what_the_agent_reported()
    {
        var cut = _host.Context.Render<OutputChip>(p => p
            .Add(c => c.Class, "danger")
            .Add(c => c.Detail, "error: Your local changes would be overwritten by merge")
            .AddChildContent("failed on mac"));
        var chip = cut.Find("button.chip");
        Assert.Equal("false", chip.GetAttribute("aria-expanded"));
        Assert.Empty(cut.FindAll(".chip-output"));

        chip.Click();

        Assert.Equal("true", cut.Find("button.chip").GetAttribute("aria-expanded"));
        Assert.Equal("error: Your local changes would be overwritten by merge", cut.Find(".chip-output").TextContent);

        // With nothing to show it stays a plain chip.
        var plain = _host.Context.Render<OutputChip>(p => p.Add(c => c.Title, "Queued by me").AddChildContent("queued for mac"));
        Assert.Empty(plain.FindAll("button"));
        Assert.Equal("Queued by me", plain.Find("span.chip").GetAttribute("title"));
    }

    [Fact]
    public void Touch_screens_get_bigger_buttons_and_chips()
    {
        var css = File.ReadAllText(Path.Combine(ModalTests.RepoRoot(), "src", "DevDash.Hub", "wwwroot", "app.css"));
        var coarse = css[css.LastIndexOf("@media (pointer: coarse)", StringComparison.Ordinal)..];

        Assert.Contains("button, .btn, .seg-btn { min-height: 40px; }", coarse);
        Assert.Contains(".chip-btn, a.chip-btn, button.chip-toggle { min-height: 32px;", coarse);
        Assert.Contains(".refresh.compact .refresh-btn, .frow-actions button { min-width: 40px;", coarse);
    }
}
