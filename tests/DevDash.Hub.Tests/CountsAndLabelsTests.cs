using System.Net;
using System.Text.RegularExpressions;
using Bunit;
using DevDash.Contracts;
using DevDash.Core.GitHub;
using DevDash.Hub.Components.Shared;
using DevDash.Hub.GitHub;
using DevDash.Hub.Services;

namespace DevDash.Hub.Tests;

/// <summary>
/// One thing, one number, one name (PLAN.md §30): the Overview counts review requests as the nav badge does, "my
/// issues" are labelled as the ones assigned to or mentioning me, the palette lists every page, and Open in T3 is
/// queued without a dialog everywhere, as the palette always did.
/// </summary>
public sealed partial class CountsAndLabelsTests
{
    private static async Task<string> PageAsync(HubFactory factory, string page) => WebUtility.HtmlDecode(await factory.CreateClient().GetStringAsync(page));

    private static async Task<HubFactory> WithGitHubAsync()
    {
        var factory = new HubFactory();
        var agent = factory.CreateAgentClient(await factory.IssueKeyAsync());
        (await agent.PostAsync("/api/v1/snapshots", System.Net.Http.Json.JsonContent.Create(HubFactory.Snapshot(), options: SnapshotSchema.JsonOptions))).EnsureSuccessStatusCode();
        var now = DateTimeOffset.UtcNow;
        await Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<GitHubStore>(factory.Services).SetAsync(new GitHubSnapshot
        {
            ViewerLogin = "me",
            FetchedAt = now,
            PullRequests =
            [
                new PullRequestInfo { Repo = "acme/widget", Number = 3, Title = "Please review", Url = "https://github.com/acme/widget/pull/3", ReviewRequested = true, Author = "octocat", UpdatedAt = now.AddDays(-1), CreatedAt = now.AddDays(-2) },
                // A bot's draft nobody has touched for months: the GitHub page and the badge leave it out.
                new PullRequestInfo { Repo = "acme/widget", Number = 4, Title = "Bump everything", Url = "https://github.com/acme/widget/pull/4", ReviewRequested = true, IsDraft = true, Author = "dependabot[bot]", UpdatedAt = now.AddDays(-90), CreatedAt = now.AddDays(-90) },
            ],
            Issues = [new IssueInfo { Repo = "acme/widget", Number = 9, Title = "Login breaks on Safari", Url = "https://github.com/acme/widget/issues/9", Assigned = true, UpdatedAt = now }],
        });
        return factory;
    }

    [Fact]
    public async Task The_overview_counts_review_requests_as_the_badge_does()
    {
        using var factory = await WithGitHubAsync();

        var html = await PageAsync(factory, "/");

        Assert.Equal(1, Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<NavCounts>(factory.Services).GitHub());
        Assert.Equal("1", ReviewTile().Match(html).Groups[1].Value);
        Assert.Contains("1 to review", html);
    }

    [Fact]
    public async Task Issues_for_me_are_labelled_as_that()
    {
        using var factory = await WithGitHubAsync();

        var repo = await PageAsync(factory, "/repo?key=github.com%2Facme%2Fwidget");
        var overview = await PageAsync(factory, "/");

        Assert.Contains("My issues", repo);
        Assert.Contains("assigned to you or mentioning you", repo);
        Assert.DoesNotContain(">Open issues", repo);
        Assert.Contains("assigned to me or mentioning me", overview);
    }

    [Fact]
    public async Task With_no_github_token_the_issues_page_says_so_rather_than_waiting()
    {
        using var factory = new HubFactory();
        Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions.GetRequiredService<GitHubStore>(factory.Services).SetStatus(s => s with { Enabled = true, LastError = "No GitHub token. Set GITHUB_TOKEN, or log in with `gh auth login`." });

        var html = await PageAsync(factory, "/issues");

        Assert.Contains("No issues can be listed until GitHub answers", html);
        Assert.Contains("No GitHub token.", html);
        Assert.DoesNotContain("Waiting for the first GitHub poll", html);
    }

    [Fact]
    public void The_palette_lists_the_claude_page()
    {
        var claude = Assert.Single(Palette.Pages, p => p.Id == "page:claude");
        Assert.Equal("claude", claude.Url);
        Assert.Contains(Palette.Search("mcp", Palette.Pages, []), i => i.Id == "page:claude");
    }

    [Fact]
    public async Task A_direct_button_queues_on_the_click_with_no_dialog()
    {
        using var host = new ComponentHost();
        await host.ReportAsync(HubFactory.Snapshot("mac", actions: true, version: "0.8.4"));
        var cut = host.Context.Render<ActionButton>(p => p
            .Add(b => b.Machine, host.Get<SnapshotStore>().Get("mac")!)
            .Add(b => b.Action, AgentAction.Fetch("/dev/widget"))
            .Add(b => b.Label, "Fetch")
            .Add(b => b.Direct, true));
        Assert.DoesNotContain("You confirm first", cut.Find("button").GetAttribute("title"));

        cut.Find("button").Click();

        Assert.Empty(cut.FindAll("[role=dialog]"));
        cut.WaitForAssertion(() => Assert.Single(host.Get<ActionQueue>().RecentAsync().Result, a => a.MachineId == "mac"));
    }

    [Theory]
    [InlineData("Components/Pages/RepoDetail.razor")]
    [InlineData("Components/Shared/LeftOffList.razor")]
    public void Open_in_t3_is_not_confirmed_on_the_pages_as_in_the_palette(string file)
    {
        var source = File.ReadAllText(Path.Combine(ModalTests.RepoRoot(), "src", "DevDash.Hub", file));
        var button = Regex.Match(source, @"<ActionButton(?:(?!<ActionButton).)*?AgentAction\.OpenInT3.*?/>", RegexOptions.Singleline).Value;

        Assert.NotEmpty(button);
        Assert.Contains("Direct=\"true\"", button);
    }

    [GeneratedRegex(@"<div class=""value"">(\d+)</div>\s*<div class=""label"">PRs waiting for my review")]
    private static partial Regex ReviewTile();
}
