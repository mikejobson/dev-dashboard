using System.Text.Json;
using DevDash.Agent.Updates;
using DevDash.Contracts;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace DevDash.Agent.Actions;

/// <summary>
/// Polls the hub for this machine's queued actions, runs each through <see cref="ActionExecutor"/>,
/// reports the result, and asks for a rescan so the dashboard catches up.
/// <para>
/// It polls when there is something this machine would accept: git actions (<c>Agent:Actions:Enabled</c>)
/// or an update request (<c>Agent:Updates:Mode</c> notify or auto). With both off it does nothing at
/// all, not even poll. Polling for updates does not make git actions runnable: the executor checks
/// each action against the switch for its own kind. An agent that polls also takes refresh requests,
/// which run nothing in a repository.
/// </para>
/// <para>
/// The poll is a long poll: the agent asks the hub to hold the request open for
/// <c>Agent:Actions:LongPollSeconds</c> and asks again as soon as it answers, so a click in the dashboard
/// reaches the agent at once and the hub still never dials an agent. When the hub answers straight
/// away with nothing (an older hub), or fails, it falls back to asking every
/// <c>Agent:Actions:PollSeconds</c>.
/// </para>
/// </summary>
public sealed class ActionWorker(
    ActionsClient hub,
    ActionExecutor executor,
    RescanRequests rescans,
    IOptionsMonitor<AgentOptions> options,
    ILogger<ActionWorker> logger,
    RestartSignal? restart = null,
    UnreportedResults? unreported = null,
    TimeProvider? time = null) : BackgroundService
{
    private readonly UnreportedResults _unreported = unreported ?? new UnreportedResults(null);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>The waits between the quick attempts to report a result, before it is kept for later.</summary>
    public IReadOnlyList<TimeSpan> ReportRetries { get; init; } = [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(10)];

    /// <summary>True when a failure was not about reaching the hub but a stop that was asked for.</summary>
    private static bool Stopping(Exception ex, CancellationToken ct) => ex is OperationCanceledException && ct.IsCancellationRequested;

    /// <summary>True when the agent has any reason to ask the hub for work.</summary>
    public static bool ShouldPoll(AgentOptions options) => options.Actions.Enabled || options.Updates.AcceptsRequests;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var current = options.CurrentValue;
        if (!ShouldPoll(current))
        {
            logger.LogInformation("Agent actions and updates are both off: this agent only reports.");
            return;
        }

        var poll = TimeSpan.FromSeconds(Math.Max(5, current.Actions.PollSeconds));
        var wait = Math.Clamp(current.Actions.LongPollSeconds, 0, AgentActions.MaxClaimWaitSeconds);
        var how = wait > 0 ? $"Waiting on the hub for requests ({wait}s long poll, or every {poll.TotalSeconds}s if the hub does not hold it)" : $"Polling every {poll.TotalSeconds}s";
        if (current.Actions.Enabled)
        {
            logger.LogWarning("Agent actions are ON: allowlisted fixes confirmed in the dashboard will run in repositories under {Roots}. {How}.",
                string.Join(", ", current.ResolveRoots()), how);
        }
        else
        {
            logger.LogInformation("Agent actions are off (enable with --enable-actions). Updates are '{Mode}'. {How}: only an update or a refresh asked for from the dashboard is accepted.",
                current.Updates.ResolvedMode, how);
        }

        try
        {
            var failures = 0;
            while (!stoppingToken.IsCancellationRequested)
            {
                var started = System.Diagnostics.Stopwatch.GetTimestamp();
                PollResult result;
                try
                {
                    result = await PollAsync(wait, stoppingToken).ConfigureAwait(false);
                }
                catch (Exception ex) when (!Stopping(ex, stoppingToken))
                {
                    // Whatever went wrong (a key file that cannot be read, a hand-edited hub URL), the agent keeps
                    // running and asks again after the back-off: one bad poll must not stop the whole agent.
                    logger.LogError(ex, "Polling the hub for actions failed");
                    result = new PollResult(0, Failed: true);
                }

                failures = result.Failed ? failures + 1 : 0;
                var delay = NextDelay(result, System.Diagnostics.Stopwatch.GetElapsedTime(started), TimeSpan.FromSeconds(wait), poll, failures);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, stoppingToken).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // normal shutdown
        }
    }

    /// <summary>What one poll came to: how many actions were handled, and whether the hub could not be asked.</summary>
    public readonly record struct PollResult(int Handled, bool Failed);

    /// <summary>
    /// How long to wait before asking again.
    /// <list type="bullet">
    /// <item>Something was handled: ask again at once, there may be more.</item>
    /// <item>Nothing, after the hub held the request for most of the wait: that was a long poll timing out, so ask again at once.</item>
    /// <item>Nothing, straight away: the hub does not long-poll (an older hub, a key not bound yet, a hub shutting down).
    /// Keep the plain polling cadence, one request per <paramref name="poll"/>.</item>
    /// <item>The hub failed or could not be reached: back off, 2 s doubling up to <paramref name="poll"/>, so a hub
    /// that is restarting is found again quickly and one that is gone is not hammered.</item>
    /// </list>
    /// </summary>
    public static TimeSpan NextDelay(PollResult result, TimeSpan elapsed, TimeSpan wait, TimeSpan poll, int failures)
    {
        if (result.Failed)
        {
            var backoff = TimeSpan.FromSeconds(Math.Pow(2, Math.Clamp(failures, 1, 10)));
            return backoff < poll ? backoff : poll;
        }

        if (result.Handled > 0 || (wait > TimeSpan.Zero && elapsed >= wait / 2))
        {
            return TimeSpan.Zero;
        }

        return poll > elapsed ? poll - elapsed : TimeSpan.Zero;
    }

    /// <summary>One poll: claim, run, report, rescan. Returns how many actions were handled. Never throws for hub or git trouble.</summary>
    public async Task<int> PollOnceAsync(CancellationToken ct) => (await PollAsync(0, ct).ConfigureAwait(false)).Handled;

    /// <summary>One poll, holding it open at the hub for up to <paramref name="waitSeconds"/> when nothing is queued.</summary>
    public async Task<PollResult> PollAsync(int waitSeconds, CancellationToken ct)
    {
        // Results that did not get through before go first: the hub is reachable again, and they are older news.
        if (!await DeliverUnreportedAsync(ct).ConfigureAwait(false))
        {
            return new PollResult(0, Failed: true);
        }

        IReadOnlyList<PendingAgentAction> pending;
        try
        {
            pending = await hub.ClaimAsync(ct, waitSeconds).ConfigureAwait(false);
        }
        catch (Exception ex) when (!Stopping(ex, ct))
        {
            // The hub may be asleep or unreachable, or the key file unreadable for a moment; the next poll tries again.
            logger.LogDebug("Could not poll for actions: {Error}", ex.Message);
            return new PollResult(0, Failed: true);
        }

        var restartNeeded = false;
        foreach (var item in pending.Where(p => p.Action is not { Kind: AgentActionKind.Refresh }))
        {
            ActionOutcome outcome;
            try
            {
                outcome = await executor.ExecuteAsync(item.Action, text => _ = ProgressAsync(item.Id, text, ct), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!Stopping(ex, ct))
            {
                // The hub hands an action out once: it gets a result whatever happened.
                logger.LogError(ex, "Action {Id} failed unexpectedly", item.Id);
                outcome = new ActionOutcome(false, 1, "The agent failed while running this: " + ex.Message, [], 0);
            }

            await ReportAsync(item.Id, outcome, ct).ConfigureAwait(false);
            restartNeeded |= outcome.RestartRequired;
            foreach (var path in outcome.AffectedPaths)
            {
                rescans.Request(path);
            }
        }

        // Refreshes last, and together: they then see what the actions above changed, and several for
        // one entry (two worktrees in one folder, two people clicking) cost one rescan.
        var refreshes = pending.Where(p => p.Action is { Kind: AgentActionKind.Refresh }).ToList();
        if (refreshes.Count > 0)
        {
            var outcomes = await executor.RefreshAsync([.. refreshes.Select(r => r.Action)], ct).ConfigureAwait(false);
            for (var i = 0; i < refreshes.Count; i++)
            {
                await ReportAsync(refreshes[i].Id, outcomes[i], ct).ConfigureAwait(false);
            }
        }

        // Only after every result has been reported: the new version starts with nothing left over.
        if (restartNeeded)
        {
            restart?.Request("the agent was updated from the dashboard");
        }

        return new PollResult(pending.Count, Failed: false);
    }

    /// <summary>Tells the hub how a long action is getting on. Best effort: a hub that does not take it (before 0.8.0), or a failed call, changes nothing.</summary>
    private async Task ProgressAsync(string id, string text, CancellationToken ct)
    {
        try
        {
            await hub.ProgressAsync(id, text, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Fire and forget: nothing may escape from here.
            logger.LogDebug("Could not report progress of action {Id}: {Error}", id, ex.Message);
        }
    }

    /// <summary>
    /// Says how an action went. The hub will not hand the action out again, so this tries a few times at once, and
    /// a result that still does not get through (the hub restarting, the network down, the agent stopping) is kept
    /// in <see cref="UnreportedResults"/> and sent again before each later poll.
    /// </summary>
    private async Task ReportAsync(string id, ActionOutcome outcome, CancellationToken ct)
    {
        var result = outcome.ToResult();
        foreach (var wait in ReportRetries)
        {
            try
            {
                await Task.Delay(wait, ct).ConfigureAwait(false);
                await hub.ReportAsync(id, result, ct).ConfigureAwait(false);
                return;
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                // The hub no longer awaits it (a hub before 0.8.5 that gave up, or a row trimmed): trying again changes nothing.
                logger.LogWarning("The hub would not take the result of action {Id}: {Error}", id, ex.Message);
                return;
            }
            catch (Exception ex) when (Stopping(ex, ct))
            {
                _unreported.Add(id, result, _time.GetUtcNow());
                throw;
            }
            catch (Exception ex)
            {
                logger.LogWarning("Could not report the result of action {Id}: {Error}", id, ex.Message);
            }
        }

        _unreported.Add(id, result, _time.GetUtcNow());
        logger.LogWarning("Keeping the result of action {Id} to send again when the hub can be reached", id);
    }

    /// <summary>Sends the kept results again. False when the hub still cannot be reached (they stay kept).</summary>
    private async Task<bool> DeliverUnreportedAsync(CancellationToken ct)
    {
        foreach (var entry in _unreported.Pending(_time.GetUtcNow()))
        {
            try
            {
                await hub.ReportAsync(entry.Id, entry.Result, ct).ConfigureAwait(false);
                _unreported.Remove(entry.Id);
                logger.LogInformation("Reported the result of action {Id}, kept since {Since}", entry.Id, entry.FirstFailedAt);
            }
            catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.NotFound)
            {
                _unreported.Remove(entry.Id);
                logger.LogWarning("The hub would not take the kept result of action {Id}: {Error}", entry.Id, ex.Message);
            }
            catch (Exception ex) when (!Stopping(ex, ct))
            {
                logger.LogDebug("Could not report the kept result of action {Id}: {Error}", entry.Id, ex.Message);
                return false;
            }
        }

        return true;
    }
}

public static class ActionServices
{
    /// <summary>
    /// Registers everything agent actions need. Whether they do anything is decided by
    /// <see cref="ActionsOptions.Enabled"/> (git actions) and <see cref="UpdateOptions.Mode"/> (update requests).
    /// </summary>
    public static IServiceCollection AddAgentActions(this IServiceCollection services)
    {
        services.AddSingleton<RescanRequests>();
        services.AddSingleton<RemovalLog>(_ => new RemovalLog());
        services.AddSingleton<KnownRemotes>();
        services.AddSingleton<ITrash>(sp => Trash.ForThisMachine(sp.GetRequiredService<IOptionsMonitor<AgentOptions>>().CurrentValue.Actions));
        services.AddSingleton<ActionValidator>();
        services.AddSingleton<ProjectActions>();
        services.AddSingleton<ArchiveActions>();
        services.AddSingleton<ActionExecutor>();
        services.AddSingleton(_ => new UnreportedResults(UnreportedResults.DefaultFile()));
        // No client-wide timeout: a poll is held open by the hub, and ActionsClient gives every call its own deadline.
        services.AddHttpClient<ActionsClient>(c => c.Timeout = Timeout.InfiniteTimeSpan);
        services.AddHostedService<ActionWorker>();
        return services;
    }
}
