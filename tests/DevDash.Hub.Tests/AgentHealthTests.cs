using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using DevDash.Contracts;
using DevDash.Hub.Mcp;
using DevDash.Hub.Services;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace DevDash.Hub.Tests;

/// <summary>§29: the Agent health view on the Machines page and in the MCP list_machines tool, for new and older agents.</summary>
public sealed class AgentHealthTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 9, 0, 0, TimeSpan.Zero);

    /// <summary>A 0.9.0 agent's snapshot: one stale entry, one never read, a fetch failing in a repository and its worktree.</summary>
    private static MachineSnapshot WithHealth(DateTimeOffset now, DateTimeOffset? errorAt = null)
    {
        var snapshot = HubFactory.Snapshot("mac", now, version: "0.9.0");
        var failing = new FetchHealth
        {
            LastSuccessAt = now.AddHours(-9),
            LastAttemptAt = now.AddMinutes(-5),
            LastError = "git@example.com: Permission denied (publickey).",
            Problem = FetchProblems.Authentication,
            Failures = 3,
            NextAttemptAt = now.AddMinutes(35),
        };
        var widget = snapshot.Entries[0];
        return snapshot with
        {
            Entries =
            [
                widget with { Git = widget.Git! with { Fetch = failing }, ScanMs = 2400 },
                snapshot.Entries[1],
                new DevEntry
                {
                    Root = "/dev",
                    Name = "widget.worktrees",
                    Path = "/dev/widget.worktrees",
                    Kind = EntryKind.WorktreeContainer,
                    Children =
                    [
                        new DevEntry
                        {
                            Root = "/dev", Name = "wt", Path = "/dev/widget.worktrees/wt", Kind = EntryKind.GitRepo,
                            Git = new GitState { Branch = "wt", IsLinkedWorktree = true, CommonDir = "/dev/widget/.git", Fetch = failing },
                        },
                        new DevEntry
                        {
                            Root = "/dev", Name = "busy", Path = "/dev/widget.worktrees/busy", Kind = EntryKind.GitRepo,
                            Git = new GitState { Branch = "busy", CommonDir = "/dev/widget/.git" },
                            Error = "could not list the branches: git timed out", StaleSince = now.AddHours(-2),
                        },
                    ],
                },
                new DevEntry { Root = "/dev", Name = "broken", Path = "/dev/broken", Kind = EntryKind.NonGitFolder, Error = "fatal: not a git repository" },
            ],
            Health = new ScanHealth
            {
                ScannedAt = now.AddMinutes(-1),
                DurationMs = 81_000,
                Parallelism = 4,
                GitCalls = 593,
                GitTimeouts = 1,
                Retried = 1,
                SlowestEntries = [new EntryCost { Path = "/dev/widget", Ms = 32_000, GitCalls = 138 }],
                Commands = [new CommandCost { Name = "git status", Calls = 28, TotalMs = 41_000, MaxMs = 11_000, TimedOut = 1 }, new CommandCost { Name = "t3 thread list", Calls = 11, TotalMs = 9_000, MaxMs = 1_500 }],
                LastError = errorAt is null ? null : "The scan loop hit an unexpected error",
                LastErrorAt = errorAt,
            },
        };
    }

    private static MachineView View(MachineSnapshot snapshot) => new(snapshot, Now.AddDays(-30), Now);

    [Fact]
    public void Stale_and_unreadable_entries_are_listed_with_why_and_a_failing_fetch_once_per_repository()
    {
        var row = AgentHealthView.Of(View(WithHealth(Now)));

        Assert.True(row.Reported);
        Assert.Equal(["/dev/broken", "/dev/widget.worktrees/busy"], row.Unread.Select(u => u.Path));
        Assert.Equal((false, "fatal: not a git repository"), (row.Unread[0].Stale, row.Unread[0].Reason));
        Assert.Equal((true, Now.AddHours(-2)), (row.Unread[1].Stale, row.Unread[1].Since));

        var fetch = Assert.Single(row.FailingFetches); // the worktree shares the repository's fetches
        Assert.Equal("/dev/widget", fetch.Path);
        Assert.Equal("sign-in failed", AgentHealthView.Describe(fetch.Fetch.Problem));
        Assert.True(row.NeedsAttention);
        Assert.False(row.FailingNow);
    }

    [Fact]
    public void A_scan_error_is_current_only_while_no_full_scan_has_worked_since()
    {
        Assert.True(AgentHealthView.Of(View(WithHealth(Now, errorAt: Now))).FailingNow);
        Assert.False(AgentHealthView.Of(View(WithHealth(Now, errorAt: Now.AddHours(-3)))).FailingNow);
    }

    [Fact]
    public void An_agent_before_0_9_0_shows_what_its_snapshot_has_and_says_to_update()
    {
        var old = HubFactory.Snapshot("old", Now, version: "0.8.4");
        var row = AgentHealthView.Of(View(old with { Entries = [.. old.Entries, new DevEntry { Root = "/dev", Name = "s", Path = "/dev/s", Kind = EntryKind.GitRepo, Error = "git timed out", StaleSince = Now.AddHours(-1) }] }));

        Assert.False(row.Reported);
        Assert.Single(row.Unread);
        Assert.Empty(row.FailingFetches);

        // A 0.8.4 agent's JSON has none of the new fields: it reads as "not reported", never as an error.
        var json = JsonSerializer.Serialize(old, SnapshotSchema.JsonOptions);
        Assert.DoesNotContain("health", json, StringComparison.OrdinalIgnoreCase);
        Assert.Null(JsonSerializer.Deserialize<MachineSnapshot>(json, SnapshotSchema.JsonOptions)!.Health);
    }

    private static async Task<HubFactory> HubAsync(params MachineSnapshot[] snapshots)
    {
        var factory = new HubFactory();
        foreach (var snapshot in snapshots)
        {
            var agent = factory.CreateAgentClient(await factory.IssueKeyAsync(snapshot.Machine.MachineId));
            (await agent.PostAsync("/api/v1/snapshots", JsonContent.Create(snapshot, options: SnapshotSchema.JsonOptions))).EnsureSuccessStatusCode();
        }

        return factory;
    }

    [Fact]
    public async Task The_machines_page_shows_each_agents_health_and_asks_an_older_one_to_update()
    {
        var now = DateTimeOffset.UtcNow;
        using var factory = await HubAsync(WithHealth(now, errorAt: now.AddMinutes(1)), HubFactory.Snapshot("old", now, version: "0.8.4"));

        var response = await factory.CreateClient().GetAsync("/machines");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());

        Assert.Contains("Agent health", html);
        Assert.Contains("last scan failed", html);
        Assert.Contains("The scan loop hit an unexpected error", html);
        Assert.Contains("git status", html);
        Assert.Contains("t3 thread list", html);
        Assert.Contains("/dev/widget.worktrees/busy", html);
        Assert.Contains("could not list the branches: git timed out", html);
        Assert.Contains("sign-in failed", html);
        Assert.Contains("Permission denied (publickey)", html);
        Assert.Contains("scanned again on its own", html);
        Assert.Contains(AgentHealthView.UpdateHint, html); // the 0.8.4 agent
    }

    [Fact]
    public async Task The_MCP_machine_tool_carries_the_same_facts()
    {
        var now = DateTimeOffset.UtcNow;
        using var factory = await HubAsync(WithHealth(now), HubFactory.Snapshot("old", now, version: "0.8.4"));
        var token = (await factory.Services.GetRequiredService<McpTokenService>().IssueAsync("test-claude", McpScopes.Read, "me@example.com")).Plaintext;
        var http = factory.CreateClient();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(
            new HttpClientTransportOptions
            {
                Endpoint = new Uri(http.BaseAddress!, "/mcp"),
                TransportMode = HttpTransportMode.StreamableHttp,
                AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token },
            },
            http,
            ownsHttpClient: true));

        var result = await client.CallToolAsync("list_machines", new Dictionary<string, object?>());
        var json = JsonDocument.Parse(string.Concat(result.Content.OfType<TextContentBlock>().Select(t => t.Text))).RootElement;
        var machines = json.GetProperty("machines").EnumerateArray().ToList();

        var health = machines.Single(m => m.GetProperty("machineId").GetString() == "mac").GetProperty("health");
        Assert.True(health.GetProperty("reported").GetBoolean());
        Assert.Equal(81_000, health.GetProperty("durationMs").GetInt64());
        Assert.Equal("/dev/widget", health.GetProperty("slowestEntries")[0].GetProperty("path").GetString());
        Assert.Equal("git status", health.GetProperty("costliestCommands")[0].GetProperty("name").GetString());
        Assert.Equal(2, health.GetProperty("unreadEntryCount").GetInt32());
        Assert.Equal("stale", health.GetProperty("unreadEntries")[1].GetProperty("state").GetString());
        var fetch = Assert.Single(health.GetProperty("failingFetches").EnumerateArray());
        Assert.Equal((FetchProblems.Authentication, 3), (fetch.GetProperty("problem").GetString(), fetch.GetProperty("failures").GetInt32()));

        var old = machines.Single(m => m.GetProperty("machineId").GetString() == "old").GetProperty("health");
        Assert.False(old.GetProperty("reported").GetBoolean());
        Assert.Equal(AgentHealthView.UpdateHint, old.GetProperty("note").GetString());
    }
}
