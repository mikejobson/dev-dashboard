using Bunit;
using DevDash.Hub.Components.Layout;
using DevDash.Hub.Components.Shared;
using DevDash.Hub.Services;
using DevDash.Hub.T3;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;

namespace DevDash.Hub.Tests;

/// <summary>
/// "Start in T3" on the Issues page reads the issue's comments from GitHub before the dialog opens. It shows that it
/// is busy, a second click does not ask again, and a failure is said beside the button rather than ending the page.
/// </summary>
public sealed class T3StartButtonTests : IDisposable
{
    private readonly ComponentHost _host = new();

    public void Dispose() => _host.Dispose();

    private static T3Target Target()
    {
        var snapshot = HubFactory.Snapshot("mac", actions: true);
        var machine = new MachineView(snapshot, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        return new T3Target(new CloneView(machine, snapshot.Entries[0], null), new ActionAvailability(true, null));
    }

    private IRenderedComponent<T3StartButton> Render(Func<T3Target, Task<T3StartRequest?>> prepare) =>
        _host.Context.Render<T3StartButton>(p => p
            .Add(b => b.Targets, [Target()])
            .Add(b => b.RepoKey, "github.com/acme/widget")
            .Add(b => b.Label, "Start in T3")
            .Add(b => b.Prepare, prepare));

    [Fact]
    public void While_github_is_asked_the_button_says_so_and_a_second_click_does_not_ask_again()
    {
        var asked = 0;
        var answer = new TaskCompletionSource<T3StartRequest?>();
        var cut = Render(_ => { asked++; return answer.Task; });

        cut.Find("button").Click();
        var button = cut.Find("button");
        Assert.Equal("Reading the issue…", button.TextContent);
        Assert.Equal("true", button.GetAttribute("aria-busy"));

        button.Click();
        Assert.Equal(1, asked);

        answer.SetResult(new T3StartRequest
        {
            MachineId = "mac", RepoPath = "/dev/widget", RepoKey = "github.com/acme/widget", Prompt = "Fix #12", Title = "#12",
            WorktreeBase = "origin/main", NewBranch = "issue/12-fix",
        });
        cut.WaitForAssertion(() => Assert.NotEmpty(cut.FindAll("[role=dialog]")));
        Assert.Equal("Fix #12", cut.Find("textarea").GetAttribute("value") ?? cut.Find("textarea").TextContent);
        Assert.Equal("Start in T3", cut.Find("button").TextContent);
    }

    [Fact]
    public void A_failure_is_said_beside_the_button_and_nothing_opens()
    {
        var cut = Render(_ => throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 100 seconds elapsing."));

        cut.Find("button").Click();

        Assert.Empty(cut.FindAll("[role=dialog]"));
        Assert.Contains("Could not prepare the thread", cut.Find("[role=alert]").TextContent);
        Assert.Equal("Start in T3", cut.Find("button").TextContent);
    }
}

/// <summary>A handler that throws shows a note in place of the page, with a way back, instead of ending the session.</summary>
public sealed class PageErrorBoundaryTests : IDisposable
{
    private readonly ComponentHost _host = new();

    public void Dispose() => _host.Dispose();

    private sealed class Throws : ComponentBase
    {
        public static bool Fail { get; set; } = true;

        protected override void BuildRenderTree(Microsoft.AspNetCore.Components.Rendering.RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "button");
            builder.AddAttribute(1, "class", "boom");
            builder.AddAttribute(2, "onclick", EventCallback.Factory.Create<MouseEventArgs>(this, () =>
            {
                if (Fail)
                {
                    throw new InvalidOperationException("GitHub took too long.");
                }
            }));
            builder.AddContent(3, "Go");
            builder.CloseElement();
        }
    }

    [Fact]
    public void A_throwing_handler_shows_the_page_error_and_try_again_brings_the_page_back()
    {
        var cut = _host.Context.Render<MainLayout>(p => p.Add(l => l.Body, (RenderFragment)(b =>
        {
            b.OpenComponent<Throws>(0);
            b.CloseComponent();
        })));

        cut.Find("button.boom").Click();

        var error = cut.Find(".page-error");
        Assert.Contains("Something on this page failed.", error.TextContent);
        Assert.Contains("GitHub took too long.", error.TextContent);
        Assert.Empty(cut.FindAll("button.boom"));

        cut.FindAll(".page-error button").Single(b => b.TextContent == "Try again").Click();

        Assert.Empty(cut.FindAll(".page-error"));
        Assert.NotEmpty(cut.FindAll("button.boom"));
    }
}
