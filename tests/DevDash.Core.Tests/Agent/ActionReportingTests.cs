using System.Net;
using System.Net.Http.Json;
using DevDash.Agent;
using DevDash.Agent.Actions;
using DevDash.Agent.Git;
using DevDash.Agent.Updates;
using DevDash.Contracts;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// The agent keeps a result it could not deliver and sends it again later, even across a restart; and nothing a
/// poll can throw (an unreadable key file, a hand-edited hub URL) stops the agent.
/// </summary>
public sealed class ActionReportingTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("devdash-report-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    private sealed class StaticOptions(AgentOptions value) : IOptionsMonitor<AgentOptions>
    {
        public AgentOptions CurrentValue => value;

        public AgentOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AgentOptions, string?> listener) => null;
    }

    /// <summary>A hub that hands out one fetch, then nothing, and answers results with <see cref="ResultStatus"/>.</summary>
    private sealed class Hub : HttpMessageHandler
    {
        public HttpStatusCode ResultStatus { get; set; } = HttpStatusCode.ServiceUnavailable;

        public bool HandOut { get; set; } = true;

        public List<string> Calls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            lock (Calls)
            {
                Calls.Add(path);
            }

            if (path.EndsWith("/claim", StringComparison.Ordinal))
            {
                var actions = HandOut
                    ? [new PendingAgentAction { Id = "41", Action = AgentAction.Fetch("/dev/widget"), QueuedAt = DateTimeOffset.UnixEpoch, ExpiresAt = DateTimeOffset.UnixEpoch }]
                    : Array.Empty<PendingAgentAction>();
                HandOut = false;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(new ActionClaimResponse { Actions = actions }, options: SnapshotSchema.JsonOptions) });
            }

            return Task.FromResult(new HttpResponseMessage(path.EndsWith("/result", StringComparison.Ordinal) ? ResultStatus : HttpStatusCode.OK));
        }
    }

    private ActionWorker Worker(Hub hub, AgentOptions options, UnreportedResults journal)
    {
        var monitor = new StaticOptions(options);
        var git = new GitRunner();
        return new ActionWorker(
            new ActionsClient(new HttpClient(hub) { Timeout = Timeout.InfiniteTimeSpan }, monitor),
            new ActionExecutor(git, new ActionValidator(git, monitor), monitor, NullLogger<ActionExecutor>.Instance),
            new RescanRequests(monitor), monitor, NullLogger<ActionWorker>.Instance, unreported: journal)
        {
            ReportRetries = [TimeSpan.Zero],
        };
    }

    /// <summary>Polls for updates only, so the fetch it is handed is refused at once without touching git.</summary>
    private static AgentOptions Options(string hubUrl = "http://hub.invalid/") => new()
    {
        Roots = ["/dev"],
        MachineId = "test-machine",
        HubUrl = hubUrl,
        ApiKey = "test-key",
        Updates = new UpdateOptions { Mode = "notify" },
    };

    [Fact]
    public async Task A_result_the_hub_could_not_take_is_kept_on_disk_and_sent_before_the_next_claim_even_after_a_restart()
    {
        var file = Path.Combine(_root, "state", "agent-unreported.json");
        var hub = new Hub();

        var first = Worker(hub, Options(), new UnreportedResults(file));
        Assert.Equal(new ActionWorker.PollResult(1, false), await first.PollAsync(0, CancellationToken.None));
        Assert.True(File.Exists(file));
        var kept = Assert.Single(new UnreportedResults(file).Pending(DateTimeOffset.UtcNow));
        Assert.Equal("41", kept.Id);
        Assert.False(kept.Result.Succeeded);
        Assert.Contains("Refused", kept.Result.Output);

        // The hub still cannot take it: the poll counts as failed and nothing new is claimed.
        hub.Calls.Clear();
        Assert.True((await first.PollAsync(0, CancellationToken.None)).Failed);
        Assert.Equal(["/api/v1/actions/41/result"], hub.Calls);

        // The agent restarts and the hub is back: the kept result goes first, then the claim.
        hub.ResultStatus = HttpStatusCode.OK;
        hub.Calls.Clear();
        var restarted = Worker(hub, Options(), new UnreportedResults(file));
        Assert.Equal(new ActionWorker.PollResult(0, false), await restarted.PollAsync(0, CancellationToken.None));
        Assert.Equal(["/api/v1/actions/41/result", "/api/v1/actions/claim"], hub.Calls);
        Assert.Empty(new UnreportedResults(file).Pending(DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task A_result_the_hub_says_it_will_never_take_is_not_kept()
    {
        var journal = new UnreportedResults(Path.Combine(_root, "unreported.json"));
        var hub = new Hub { ResultStatus = HttpStatusCode.NotFound };

        await Worker(hub, Options(), journal).PollAsync(0, CancellationToken.None);

        Assert.Equal(0, journal.Count);
    }

    [Fact]
    public void Kept_results_are_dropped_after_a_week_and_capped()
    {
        var journal = new UnreportedResults(Path.Combine(_root, "unreported.json"));
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        for (var i = 0; i < UnreportedResults.Keep + 5; i++)
        {
            journal.Add(i.ToString(System.Globalization.CultureInfo.InvariantCulture), new ActionResultRequest { Succeeded = true }, start.AddMinutes(i));
        }

        Assert.Equal(UnreportedResults.Keep, journal.Count);
        Assert.Equal("5", journal.Pending(start)[0].Id); // the oldest went
        Assert.Empty(journal.Pending(start + UnreportedResults.KeepFor + TimeSpan.FromDays(1)));
    }

    [Fact]
    public async Task A_hand_edited_hub_url_or_an_unreadable_key_file_fails_the_poll_and_not_the_agent()
    {
        var hub = new Hub();
        var badUrl = Worker(hub, Options(hubUrl: "::not a url::"), new UnreportedResults(null));
        Assert.True((await badUrl.PollAsync(0, CancellationToken.None)).Failed);

        // A key file the agent cannot read: a folder where the file should be.
        var unreadable = Options();
        unreadable.ApiKey = null;
        unreadable.ApiKeyFile = Directory.CreateDirectory(Path.Combine(_root, "agent.key")).FullName;
        var badKey = Worker(hub, unreadable, new UnreportedResults(null));
        Assert.True((await badKey.PollAsync(0, CancellationToken.None)).Failed);
        Assert.Empty(hub.Calls);

        // The loop keeps going through it, backing off, until it is stopped.
        await badUrl.StartAsync(CancellationToken.None);
        await Task.Delay(300);
        Assert.False(badUrl.ExecuteTask!.IsCompleted);
        await badUrl.StopAsync(CancellationToken.None);
        Assert.True(badUrl.ExecuteTask.IsCompletedSuccessfully);
    }

    [Fact]
    public void The_agent_exits_non_zero_when_a_background_loop_failed_so_the_service_manager_starts_it_again()
    {
        var failed = new Failing();
        failed.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.Throws<AggregateException>(() => failed.ExecuteTask!.Wait());
        Assert.True(failed.ExecuteTask!.IsFaulted);
        var fine = new Fine();
        fine.StartAsync(CancellationToken.None).GetAwaiter().GetResult();
        fine.ExecuteTask!.Wait();

        Assert.Equal(AgentExit.Failed, AgentExit.Code(false, [fine, failed]));
        Assert.Equal(0, AgentExit.Code(false, [fine]));
        Assert.Equal(RestartSignal.ExitCode, AgentExit.Code(true, [fine, failed]));
    }

    private sealed class Failing : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.FromException(new IOException("disk gone"));
    }

    private sealed class Fine : BackgroundService
    {
        protected override Task ExecuteAsync(CancellationToken stoppingToken) => Task.CompletedTask;
    }

    [Fact]
    public void A_malformed_agent_json_is_reported_plainly_and_a_good_or_missing_one_is_read()
    {
        var bad = Path.Combine(_root, "bad.json");
        File.WriteAllText(bad, "{ \"Agent\": { \"HubUrl\": \"http://hub\", } oops");
        var message = AgentExit.AddUserConfig(new ConfigurationManager(), bad);
        Assert.NotNull(message);
        Assert.Contains(bad, message);
        Assert.Contains("Fix or remove the file", message);

        var good = Path.Combine(_root, "good.json");
        File.WriteAllText(good, "{ \"Agent\": { \"HubUrl\": \"http://hub.example.test\" } }");
        var configuration = new ConfigurationManager();
        Assert.Null(AgentExit.AddUserConfig(configuration, good));
        Assert.Equal("http://hub.example.test", configuration["Agent:HubUrl"]);

        Assert.Null(AgentExit.AddUserConfig(new ConfigurationManager(), Path.Combine(_root, "missing.json")));
    }
}
