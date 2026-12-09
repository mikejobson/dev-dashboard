using System.Text.RegularExpressions;
using Bunit;
using DevDash.Hub.Components.Shared;
using Microsoft.AspNetCore.Components;

namespace DevDash.Hub.Tests;

/// <summary>
/// The one dialog every confirmation uses (PLAN.md §30). The keys and the backdrop are wwwroot/modal.js; these check
/// what the server side promises it: the dialog is named by its heading, the script is handed the dialog, closing
/// always goes through the caller, and a click on the backdrop is never a server-side close.
/// </summary>
public sealed partial class ModalTests : IDisposable
{
    private readonly BunitContext _ctx = new();

    public ModalTests() => _ctx.JSInterop.Mode = JSRuntimeMode.Loose;

    public void Dispose() => _ctx.Dispose();

    [Fact]
    public void The_dialog_is_named_by_its_heading_and_holds_the_callers_content()
    {
        var cut = _ctx.Render<Modal>(p => p
            .Add(m => m.Title, "Forget work-mac?")
            .AddChildContent("<p class=\"lost\">Its history goes.</p>"));

        var dialog = cut.Find("[role=dialog]");
        Assert.Equal("true", dialog.GetAttribute("aria-modal"));
        Assert.Equal("-1", dialog.GetAttribute("tabindex"));
        var heading = cut.Find("#" + dialog.GetAttribute("aria-labelledby"));
        Assert.Equal("h3", heading.TagName, ignoreCase: true);
        Assert.Equal("Forget work-mac?", heading.TextContent);
        Assert.Equal("Its history goes.", cut.Find("p.lost").TextContent);
    }

    [Fact]
    public void Two_dialogs_get_different_heading_ids()
    {
        var a = _ctx.Render<Modal>(p => p.Add(m => m.Title, "A"));
        var b = _ctx.Render<Modal>(p => p.Add(m => m.Title, "B"));

        Assert.NotEqual(a.Find("[role=dialog]").GetAttribute("aria-labelledby"), b.Find("[role=dialog]").GetAttribute("aria-labelledby"));
    }

    [Fact]
    public async Task The_script_gets_the_dialog_once_and_lets_it_go_when_it_closes()
    {
        var module = _ctx.JSInterop.SetupModule("./modal.js");
        module.SetupVoid("open", _ => true).SetVoidResult();
        module.SetupVoid("close", _ => true).SetVoidResult();

        var cut = _ctx.Render<Modal>(p => p.Add(m => m.Title, "Revoke?"));
        cut.Render();

        Assert.Single(module.Invocations, i => i.Identifier == "open");
        await _ctx.DisposeComponentsAsync();
        Assert.Single(module.Invocations, i => i.Identifier == "close");
    }

    [Fact]
    public async Task Escape_and_the_backdrop_close_through_the_caller()
    {
        var closes = 0;
        var cut = _ctx.Render<Modal>(p => p
            .Add(m => m.Title, "Run this?")
            .Add(m => m.OnClose, EventCallback.Factory.Create(this, () => closes++)));

        await cut.InvokeAsync(() => cut.Instance.RequestClose());

        Assert.Equal(1, closes);
    }

    [Fact]
    public void A_click_on_the_backdrop_is_not_handled_on_the_server()
    {
        // The old dialogs closed on any click that reached the backdrop, including the end of a text selection
        // started inside, and threw away what had been typed. The script decides now; the server never does.
        var cut = _ctx.Render<Modal>(p => p.Add(m => m.Title, "Start a thread?"));

        Assert.False(cut.Find(".modal-backdrop").HasAttribute("blazor:onclick"));
    }

    [Fact]
    public void Every_dialog_in_the_hub_is_a_Modal()
    {
        var components = Path.Combine(RepoRoot(), "src", "DevDash.Hub", "Components");
        var copies = Directory.EnumerateFiles(components, "*.razor", SearchOption.AllDirectories)
            .Where(f => Path.GetFileName(f) != "Modal.razor")
            .Where(f => BackdropOrDialog().IsMatch(File.ReadAllText(f)))
            .Select(f => Path.GetRelativePath(components, f))
            .ToList();

        // The command palette is its own kind of dialog, with its own script (palette.js).
        Assert.Equal([Path.Combine("Layout", "CommandPalette.razor")], copies);
    }

    [Fact]
    public void The_script_traps_focus_closes_on_escape_and_only_closes_on_an_unedited_backdrop_press()
    {
        var js = File.ReadAllText(Path.Combine(RepoRoot(), "src", "DevDash.Hub", "wwwroot", "modal.js"));

        Assert.Contains("event.key === 'Escape'", js);
        Assert.Contains("event.key !== 'Tab'", js);
        Assert.Contains("addEventListener('input', entry.onEdit)", js);
        Assert.Contains("event.target === backdrop && entry.pressedBackdrop && !entry.edited", js);
        Assert.Contains("entry.returnTo.focus()", js);
    }

    [Fact]
    public void A_dialog_opened_from_a_table_cell_does_not_inherit_its_alignment()
    {
        // Forget, Revoke and Run sit in right-aligned, nowrap cells; the dialog renders inside them.
        var css = File.ReadAllText(Path.Combine(RepoRoot(), "src", "DevDash.Hub", "wwwroot", "app.css"));

        Assert.Contains(".modal-backdrop { text-align: left; white-space: normal; font-weight: normal; }", css);
    }

    internal static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "DevDash.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new InvalidOperationException("No repository root above " + AppContext.BaseDirectory);
    }

    [GeneratedRegex(@"class=""modal-backdrop""|aria-modal=""true""")]
    private static partial Regex BackdropOrDialog();
}
