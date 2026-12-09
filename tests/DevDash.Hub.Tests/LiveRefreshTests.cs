using Bunit;
using DevDash.Hub.Components;
using DevDash.Hub.Components.Layout;
using DevDash.Hub.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Rendering;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;

namespace DevDash.Hub.Tests;

/// <summary>
/// A page refreshes itself when the dashboard changes. A refresh that fails for a reason other than the circuit
/// going away is logged and shown ("could not refresh"), instead of the page silently stopping (PLAN.md §30).
/// </summary>
public sealed class LiveRefreshTests : IDisposable
{
    private readonly ComponentHost _host = new();
    private readonly ListLogger _log = new();

    public LiveRefreshTests() => _host.Context.Services.AddSingleton<ILogger<LivePage>>(_log);

    public void Dispose() => _host.Dispose();

    public sealed class Flaky : LivePage
    {
        [Parameter] public Func<Task> Load { get; set; } = () => Task.CompletedTask;

        public int Loads { get; private set; }

        protected override async Task LoadAsync()
        {
            Loads++;
            await Load();
        }

        protected override void BuildRenderTree(RenderTreeBuilder builder)
        {
            builder.OpenElement(0, "p");
            builder.AddAttribute(1, "class", "flaky");
            builder.AddContent(2, $"loaded {Loads} times");
            builder.CloseElement();
        }
    }

    private sealed class ListLogger : ILogger<LivePage>
    {
        public List<(LogLevel Level, Exception? Error)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, exception));
    }

    private (IRenderedComponent<MainLayout> Layout, Func<Flaky> Page) Render(Func<Task> load)
    {
        var cut = _host.Context.Render<MainLayout>(p => p.Add(l => l.Body, (RenderFragment)(b =>
        {
            b.OpenComponent<Flaky>(0);
            b.AddComponentParameter(1, nameof(Flaky.Load), load);
            b.CloseComponent();
        })));
        return (cut, () => cut.FindComponent<Flaky>().Instance);
    }

    [Fact]
    public void A_failed_refresh_is_logged_and_shown_and_try_again_clears_it()
    {
        var fail = false;
        var (layout, page) = Render(() => fail ? throw new InvalidOperationException("database is locked") : Task.CompletedTask);
        Assert.Empty(layout.FindAll(".refresh-failed"));

        fail = true;
        _host.Get<DashboardNotifier>().Notify(DashboardChange.Machines);

        layout.WaitForAssertion(() => Assert.Contains("database is locked", layout.Find(".refresh-failed").TextContent));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Error?.Message == "database is locked");
        Assert.NotEmpty(layout.FindAll("p.flaky")); // the page keeps what it had

        fail = false;
        layout.Find(".refresh-failed button").Click();

        layout.WaitForAssertion(() => Assert.Empty(layout.FindAll(".refresh-failed")));
        Assert.Equal(3, page().Loads);
    }

    [Fact]
    public async Task A_refresh_cut_off_by_the_circuit_going_away_is_not_reported()
    {
        var fail = false;
        var (layout, page) = Render(() => fail ? throw new JSDisconnectedException("gone") : Task.CompletedTask);

        fail = true;
        _host.Get<DashboardNotifier>().Notify(DashboardChange.Machines);

        // Nothing is drawn when it fails this way, so there is no render to wait for.
        for (var waited = 0; page().Loads < 2 && waited < 5000; waited += 20)
        {
            await Task.Delay(20);
        }

        Assert.Equal(2, page().Loads);
        Assert.Empty(layout.FindAll(".refresh-failed"));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Error);
    }
}
