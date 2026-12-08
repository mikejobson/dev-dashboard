using Bunit;
using DevDash.Hub.Auth;
using DevDash.Hub.Components.Pages;
using DevDash.Hub.Components.Shared;
using DevDash.Hub.Data;
using DevDash.Hub.Mcp;
using DevDash.Hub.Services;
using Microsoft.EntityFrameworkCore;

namespace DevDash.Hub.Tests;

/// <summary>
/// Forgetting a machine or a removed project and revoking a key or token cannot be undone from the hub, so each asks
/// first and says what is lost (PLAN.md §30). Nothing happens until the dialog's own button is pressed.
/// </summary>
public sealed class IrreversibleButtonTests : IDisposable
{
    private readonly ComponentHost _host = new();

    public void Dispose() => _host.Dispose();

    [Fact]
    public async Task Forgetting_an_archived_project_says_restore_goes_and_where_the_archive_is()
    {
        var dbFactory = _host.Get<IDbContextFactory<DevDashDbContext>>();
        await using (var db = await dbFactory.CreateDbContextAsync())
        {
            db.RemovedProjects.Add(new RemovedProjectEntity
            {
                MachineId = "mac", MachineName = "mac-host", Name = "widget", Path = "/dev/widget", Kind = RemovedProjectKinds.Archived,
                ArchivePath = "/archive/widget-2026-12-01.tar.zst", ArchiveSha256 = new string('a', 64), RemovedAt = DateTimeOffset.UtcNow, RemovedBy = "me",
            });
            await db.SaveChangesAsync();
        }

        var tombstones = _host.Get<TombstoneStore>();
        var items = await tombstones.ListAsync();
        var cut = _host.Context.Render<RemovedProjects>(p => p.Add(r => r.Items, items));

        cut.FindAll("button").Single(b => b.TextContent == "Forget").Click();

        var dialog = cut.Find("[role=dialog]");
        Assert.Contains("Forget widget?", dialog.TextContent);
        Assert.Contains("Restore is no longer offered", dialog.TextContent);
        Assert.Contains("/archive/widget-2026-12-01.tar.zst", dialog.TextContent);
        Assert.Single(await tombstones.ListAsync());

        cut.Find(".modal-actions button.primary").Click();

        Assert.Empty(await tombstones.ListAsync());
    }

    [Fact]
    public async Task Forgetting_a_machine_says_its_history_goes()
    {
        await _host.ReportAsync(HubFactory.Snapshot("mac"));
        var cut = _host.Context.Render<Machines>();

        cut.FindAll("button").Single(b => b.TextContent == "Forget").Click();

        var dialog = cut.Find("[role=dialog]");
        Assert.Contains("Forget mac-host?", dialog.TextContent);
        Assert.Contains("its history", dialog.TextContent);
        Assert.NotNull(_host.Get<SnapshotStore>().Get("mac"));

        cut.Find(".modal-actions button.primary").Click();

        Assert.Null(_host.Get<SnapshotStore>().Get("mac"));
    }

    [Fact]
    public async Task Revoking_an_agent_key_says_that_agent_goes_offline_until_it_is_rekeyed()
    {
        await _host.ReportAsync(HubFactory.Snapshot("mac"));
        var keys = _host.Get<ApiKeyService>();
        var cut = _host.Context.Render<Machines>();

        cut.FindAll("button").First(b => b.TextContent == "Revoke").Click();

        var dialog = cut.Find("[role=dialog]");
        Assert.Contains("The agent on mac-host", dialog.TextContent);
        Assert.Contains("until it is given a new key", dialog.TextContent);
        Assert.All(await keys.ListAsync(), k => Assert.Null(k.RevokedAt));

        cut.FindAll(".modal-actions button").Single(b => b.TextContent == "Cancel").Click();
        Assert.Empty(cut.FindAll("[role=dialog]"));
        Assert.All(await keys.ListAsync(), k => Assert.Null(k.RevokedAt));

        cut.FindAll("button").First(b => b.TextContent == "Revoke").Click();
        cut.Find(".modal-actions button.primary").Click();

        Assert.Single(await keys.ListAsync(), k => k.RevokedAt is not null);
    }

    [Fact]
    public async Task Revoking_an_mcp_token_asks_first()
    {
        var tokens = _host.Get<McpTokenService>();
        await tokens.IssueAsync("laptop Claude Code", McpScopes.Read, "me");
        var cut = _host.Context.Render<Claude>();

        cut.FindAll("button").Single(b => b.TextContent == "Revoke").Click();

        Assert.Contains("Revoke the token “laptop Claude Code”?", cut.Find("[role=dialog] h3").TextContent);
        Assert.Null(Assert.Single(await tokens.ListAsync()).RevokedAt);

        cut.Find(".modal-actions button.primary").Click();

        Assert.NotNull(Assert.Single(await tokens.ListAsync()).RevokedAt);
    }
}
