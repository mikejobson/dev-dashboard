using Bunit;
using DevDash.Hub.Components.Shared;
using Microsoft.AspNetCore.Components;

namespace DevDash.Hub.Tests;

/// <summary>The button for things that cannot be undone from the hub: it asks, says what is lost, and only then acts.</summary>
public sealed class ConfirmButtonTests : IDisposable
{
    private readonly BunitContext _ctx = new();
    private int _done;

    public ConfirmButtonTests() => _ctx.JSInterop.Mode = JSRuntimeMode.Loose;

    public void Dispose() => _ctx.Dispose();

    private IRenderedComponent<ConfirmButton> Render(Func<Task>? onConfirm = null) => _ctx.Render<ConfirmButton>(p => p
        .Add(b => b.Label, "Forget")
        .Add(b => b.Ask, "Forget work-mac?")
        .Add(b => b.Confirm, "Forget work-mac")
        .Add(b => b.OnConfirm, EventCallback.Factory.Create(this, onConfirm ?? (() => { _done++; return Task.CompletedTask; })))
        .AddChildContent("<p class=\"lost\">Its history on the hub is deleted.</p>"));

    [Fact]
    public void A_click_asks_first_and_does_nothing_yet()
    {
        var cut = Render();
        Assert.Empty(cut.FindAll("[role=dialog]"));

        cut.Find("button.danger").Click();

        Assert.Equal("Forget work-mac?", cut.Find("[role=dialog] h3").TextContent);
        Assert.Equal("Its history on the hub is deleted.", cut.Find("p.lost").TextContent);
        Assert.Equal(0, _done);
    }

    [Fact]
    public void Cancel_closes_without_acting()
    {
        var cut = Render();
        cut.Find("button.danger").Click();

        cut.FindAll(".modal-actions button").Single(b => b.TextContent == "Cancel").Click();

        Assert.Empty(cut.FindAll("[role=dialog]"));
        Assert.Equal(0, _done);
    }

    [Fact]
    public void Confirming_acts_once_and_closes()
    {
        var cut = Render();
        cut.Find("button.danger").Click();

        cut.Find(".modal-actions button.primary").Click();

        Assert.Equal(1, _done);
        Assert.Empty(cut.FindAll("[role=dialog]"));
    }

    [Fact]
    public void A_failure_stays_in_the_dialog()
    {
        var cut = Render(() => throw new InvalidOperationException("the database is locked"));
        cut.Find("button.danger").Click();

        cut.Find(".modal-actions button.primary").Click();

        Assert.Contains("the database is locked", cut.Find("[role=dialog] .banner.danger").TextContent);
    }
}
