using Microsoft.AspNetCore.Components.Server;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace DevDash.Hub.Tests;

/// <summary>
/// A tab that loses its connection (a laptop asleep overnight, a locked phone) gets its page back as it was, with
/// what was typed, when it reconnects: the hub keeps the dropped session for hours, not minutes (PLAN.md §30).
/// </summary>
public sealed class ReconnectTests
{
    [Fact]
    public void A_dropped_session_is_kept_overnight()
    {
        using var factory = new HubFactory();
        var circuits = factory.Services.GetRequiredService<IOptions<CircuitOptions>>().Value;

        Assert.True(circuits.DisconnectedCircuitRetentionPeriod >= TimeSpan.FromHours(8), $"kept for {circuits.DisconnectedCircuitRetentionPeriod}");
        Assert.InRange(circuits.DisconnectedCircuitMaxRetained, 5, 100);
    }

    [Fact]
    public void The_reconnect_script_tries_again_when_the_tab_is_looked_at_and_reloads_only_when_the_session_is_gone()
    {
        var script = File.ReadAllText(Path.Combine(ModalTests.RepoRoot(), "src", "DevDash.Hub", "Components", "Layout", "ReconnectModal.razor.js"));

        Assert.Contains("document.addEventListener(\"visibilitychange\", retryWhenDocumentBecomesVisible)", script);
        Assert.Contains("await Blazor.reconnect()", script);
        // A reload loses what was typed, so it is the last resort: after the server says the session is gone.
        Assert.Contains("const resumeSuccessful = await Blazor.resumeCircuit();", script);
        Assert.Contains("resumeOrReload();", script);
    }
}
