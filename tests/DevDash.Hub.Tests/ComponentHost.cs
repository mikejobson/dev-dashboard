using System.Net.Http.Json;
using Bunit;
using DevDash.Contracts;
using DevDash.Hub.Services;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.Extensions.DependencyInjection;

namespace DevDash.Hub.Tests;

/// <summary>
/// A real hub (<see cref="HubFactory"/>) behind a bUnit context, so a page or component can be rendered with the
/// hub's own services and then clicked. The browser half (modal.js, palette.js) does not run: JS calls are ignored.
/// </summary>
public sealed class ComponentHost : IDisposable
{
    public ComponentHost(HubFactory? factory = null)
    {
        Factory = factory ?? new HubFactory();
        _ = Factory.Services; // starts the hub, which creates the database
        Context = new BunitContext();
        Context.JSInterop.Mode = JSRuntimeMode.Loose;
        // Signed in as "me", as the hub's own sign-in would put it; the per-circuit services see that user.
        Context.AddAuthorization().SetAuthorized("me").SetClaims(new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.NameIdentifier, "me"));
        Context.Services.AddScoped(sp => new ActionBoard(Get<ActionQueue>(), sp.GetRequiredService<AuthenticationStateProvider>()));
        Context.Services.AddScoped(sp => new RefreshBoard(Get<RefreshService>(), sp.GetRequiredService<AuthenticationStateProvider>(), Get<TimeProvider>()));
        Context.Services.AddFallbackServiceProvider(Factory.Services);
    }

    public HubFactory Factory { get; }

    public BunitContext Context { get; }

    public T Get<T>() where T : notnull => Factory.Services.GetRequiredService<T>();

    /// <summary>Has a machine report a snapshot, as its agent would.</summary>
    public async Task ReportAsync(MachineSnapshot snapshot)
    {
        var agent = Factory.CreateAgentClient(await Factory.IssueKeyAsync(snapshot.Machine.MachineId));
        var response = await agent.PostAsync("/api/v1/snapshots", JsonContent.Create(snapshot, options: SnapshotSchema.JsonOptions));
        response.EnsureSuccessStatusCode();
    }

    public void Dispose()
    {
        Context.Dispose();
        Factory.Dispose();
    }
}
