using System.Net.Http.Json;
using Bunit;
using DevDash.Contracts;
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
