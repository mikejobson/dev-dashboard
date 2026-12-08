using DevDash.Hub.GitHub;
using DevDash.Hub.Services;
using DevDash.Hub.Updates;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DevDash.Hub.Tests;

/// <summary>
/// The hub's background loops survive anything a poll can throw. An exception escaping a
/// <see cref="Microsoft.Extensions.Hosting.BackgroundService"/> stops the whole host by default, and Docker then
/// restarts it into the same failure.
/// </summary>
public class BackgroundLoopTests
{
    /// <summary>Fails every request with something no catch list would name.</summary>
    private sealed class Throwing(Exception exception) : HttpMessageHandler
    {
        public int Calls;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            throw exception;
        }
    }

    private sealed class Token : IGitHubTokenProvider
    {
        public Task<string?> GetTokenAsync(CancellationToken ct) => Task.FromResult<string?>("token");

        public void Invalidate()
        {
        }
    }

    private sealed class Monitor<T>(T value) : IOptionsMonitor<T>
    {
        public T CurrentValue => value;

        public T Get(string? name) => value;

        public IDisposable? OnChange(Action<T, string?> listener) => null;
    }

    [Fact]
    public async Task A_GitHub_poll_that_throws_something_unexpected_is_recorded_and_the_poller_keeps_running()
    {
        using var factory = new HubFactory();
        var store = factory.Services.GetRequiredService<GitHubStore>();
        var handler = new Throwing(new ArgumentException("An item with the same key has already been added."));
        var options = new Monitor<GitHubOptions>(new GitHubOptions { Enabled = true, PollIntervalMinutes = 60 });
        var client = new GitHubClient(new HttpClient(handler), new Token(), options, TimeProvider.System);
        var poller = new GitHubPoller(client, store, factory.Services.GetRequiredService<SnapshotStore>(), factory.Services.GetRequiredService<DashboardNotifier>(),
            options, TimeProvider.System, NullLogger<GitHubPoller>.Instance);

        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Contains("same key", store.Status.LastError);
        Assert.False(store.Status.Polling);

        // The loop itself: the first poll fails, and the service is still running afterwards.
        await poller.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && handler.Calls < 2; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(handler.Calls >= 2);
        Assert.False(poller.ExecuteTask!.IsCompleted);
        await poller.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task A_release_check_that_throws_something_unexpected_keeps_the_last_answer_and_the_poller_running()
    {
        using var factory = new HubFactory();
        var store = factory.Services.GetRequiredService<ReleaseStore>();
        var handler = new Throwing(new InvalidCastException("not what anyone expected"));
        var hub = new Monitor<HubOptions>(new HubOptions());
        var client = new ReleaseClient(new HttpClient(handler), new Token(), hub, new Monitor<GitHubOptions>(new GitHubOptions()), NullLogger<ReleaseClient>.Instance);
        var poller = new ReleasePoller(client, store, hub, TimeProvider.System, NullLogger<ReleasePoller>.Instance);

        await poller.PollOnceAsync(CancellationToken.None);
        Assert.Contains("not what anyone expected", store.Status.LastError);

        await poller.StartAsync(CancellationToken.None);
        for (var i = 0; i < 100 && handler.Calls < 2; i++)
        {
            await Task.Delay(20);
        }

        Assert.True(handler.Calls >= 2);
        Assert.False(poller.ExecuteTask!.IsCompleted);
        await poller.StopAsync(CancellationToken.None);
    }
}
