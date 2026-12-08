using DevDash.Agent;
using DevDash.Contracts;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// The pieces that keep file-change rescans in check: the per-entry throttle, the pending list that a full
/// scan settles without losing what arrived while it ran, and the filter that decides which changed paths
/// call for a rescan at all. All pure: a fixed clock, made-up paths.
/// </summary>
public sealed class RescanThrottleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 3, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly (string, string) Widget = ("/dev", "widget");
    private static readonly (string, string) Gadget = ("/dev", "gadget");

    private static TimeSpan Min(double minutes) => TimeSpan.FromMinutes(minutes);

    // ---- the throttle ---------------------------------------------------------------------------

    [Fact]
    public void An_entry_never_rescanned_may_go_at_once()
    {
        var throttle = new RescanThrottle(Min(1), Min(5));

        Assert.Null(throttle.NotBefore(Widget));
        Assert.True(throttle.IsDue(Widget, T0));
    }

    [Fact]
    public void After_a_rescan_the_entry_waits_the_minimum()
    {
        var throttle = new RescanThrottle(Min(1), Min(5));
        throttle.Scanned(Widget, T0);

        Assert.Equal(T0 + Min(1), throttle.NotBefore(Widget));
        Assert.False(throttle.IsDue(Widget, T0 + TimeSpan.FromSeconds(59)));
        Assert.True(throttle.IsDue(Widget, T0 + Min(1)));
        Assert.True(throttle.IsDue(Gadget, T0)); // one entry's wait is its own
    }

    [Fact]
    public void Changes_that_keep_coming_back_the_wait_off_to_the_maximum()
    {
        var throttle = new RescanThrottle(Min(1), Min(5));
        var now = T0;
        var waits = new List<TimeSpan>();
        for (var i = 0; i < 6; i++)
        {
            throttle.Scanned(Widget, now);
            var next = throttle.NotBefore(Widget)!.Value;
            waits.Add(next - now);
            now = next; // rescanned the moment it may go: something is writing all the time
        }

        Assert.Equal([Min(1), Min(2), Min(4), Min(5), Min(5), Min(5)], waits);
    }

    [Fact]
    public void A_quiet_spell_of_one_wait_brings_it_back_to_the_minimum()
    {
        var throttle = new RescanThrottle(Min(1), Min(5));
        throttle.Scanned(Widget, T0);
        throttle.Scanned(Widget, T0 + Min(1)); // busy: 2 minutes
        Assert.Equal(T0 + Min(3), throttle.NotBefore(Widget));

        throttle.Scanned(Widget, T0 + Min(6)); // allowed at 3, came at 6: quiet for a whole wait
        Assert.Equal(T0 + Min(7), throttle.NotBefore(Widget));
    }

    [Fact]
    public void Pruning_forgets_entries_not_rescanned_for_a_long_time()
    {
        var throttle = new RescanThrottle(Min(1), Min(5));
        throttle.Scanned(Widget, T0);
        throttle.Scanned(Gadget, T0 + Min(30));

        throttle.Prune(T0 + Min(30));

        Assert.Null(throttle.NotBefore(Widget));
        Assert.NotNull(throttle.NotBefore(Gadget));
    }

    // ---- the pending list -----------------------------------------------------------------------

    [Fact]
    public void A_full_scan_settles_only_what_was_asked_for_before_it_started()
    {
        var pending = new PendingRescans();
        Assert.True(pending.Add(Widget));
        Assert.False(pending.Add(Widget)); // already waiting

        var mark = pending.Mark(); // the full scan starts
        pending.Add(Gadget);       // a change while it runs: what it read of gadget may be from before
        pending.SettleUpTo(mark);  // the full scan ends

        var left = Assert.Single(pending.Waiting());
        Assert.Equal("gadget", left.Name);
    }

    [Fact]
    public void An_entry_asked_for_again_during_the_full_scan_stays()
    {
        var pending = new PendingRescans();
        pending.Add(Widget);
        var mark = pending.Mark();
        pending.Add(Widget, urgent: true); // an action changed it while the scan ran
        pending.SettleUpTo(mark);

        var left = Assert.Single(pending.Waiting());
        Assert.True(left.Urgent);
    }

    [Fact]
    public void Taking_an_entry_keeps_a_request_that_came_after_it_was_read()
    {
        var pending = new PendingRescans();
        pending.Add(Widget);
        var read = Assert.Single(pending.Waiting());
        pending.Add(Widget); // changed again while it was being rescanned

        pending.Taken(Widget, read.Sequence);
        Assert.Single(pending.Waiting());

        pending.Taken(Widget, pending.Waiting()[0].Sequence);
        Assert.True(pending.IsEmpty);
    }

    [Fact]
    public void Urgent_sticks_until_the_entry_is_taken()
    {
        var pending = new PendingRescans();
        pending.Add(Widget, urgent: true);
        pending.Add(Widget); // a file change after the action's request

        Assert.True(Assert.Single(pending.Waiting()).Urgent);
    }

    // ---- which changes call for a rescan --------------------------------------------------------

    private static string P(params string[] parts) => Path.Combine([Root, .. parts]);

    private static readonly string Root = Path.Combine(Path.GetTempPath(), "devdash-watch-root");

    [Theory]
    [InlineData("widget/src/app.cs")]
    [InlineData("widget/README.md")]
    [InlineData("widget/.env")]
    [InlineData("widget/.git/HEAD")]                    // a checkout
    [InlineData("widget/.git/index")]                   // staging, a commit
    [InlineData("widget/.git/packed-refs")]
    [InlineData("widget/.git/refs/heads/main")]         // a commit, a new branch
    [InlineData("widget/.git/refs/heads/feature/login")]
    [InlineData("widget/.git/refs/tags/v1.0")]
    [InlineData("widget/.git/refs/stash")]
    [InlineData("widget.worktrees/feature/.git/HEAD")] // the repository in a folder of worktrees
    public void Changes_that_matter_rescan_the_entry(string relative)
    {
        var expected = relative.Split('/')[0];
        Assert.Equal(expected, AgentWorker.EntryToRescan(Root, P(relative.Split('/'))));
    }

    [Theory]
    [InlineData("widget/.git/FETCH_HEAD")]               // the agent's own fetch
    [InlineData("widget/.git/refs/remotes/origin/main")] // the agent's own fetch
    [InlineData("widget/.git/objects/ab/cdef")]
    [InlineData("widget/.git/logs/HEAD")]
    [InlineData("widget/.git/index.lock")]
    [InlineData("widget/.git/refs/heads/main.lock")]
    [InlineData("widget/.git")]
    [InlineData("widget/node_modules/left-pad/index.js")]
    [InlineData("widget/bin/Debug/app.dll")]
    [InlineData("widget/obj/project.assets.json")]
    [InlineData("widget/.next/cache/x")]
    [InlineData("widget/__pycache__/a.pyc")]
    [InlineData("widget/.turbo/log")]
    [InlineData("widget/coverage/lcov.info")]
    [InlineData("widget/logs/server.log")]
    [InlineData("widget/.DS_Store")]
    [InlineData("widget/vendor/lib/.git/HEAD")]          // a nested repository's own git folder
    [InlineData(".cache/anything")]                     // a hidden folder in the root is not an entry
    public void Noise_does_not(string relative)
    {
        Assert.Null(AgentWorker.EntryToRescan(Root, P(relative.Split('/'))));
    }

    // ---- what a lighter rescan keeps --------------------------------------------------------------

    [Fact]
    public void A_rescan_that_did_not_ask_T3_keeps_the_threads_from_the_full_scan()
    {
        var t3 = new T3Project { ProjectId = "p1" };
        var old = new DevEntry
        {
            Name = "widget.worktrees", Path = "/dev/widget.worktrees", Root = "/dev", Kind = EntryKind.WorktreeContainer, T3 = t3,
            Children = [new DevEntry { Name = "feature", Path = "/dev/widget.worktrees/feature", Root = "/dev", Kind = EntryKind.GitRepo, T3 = t3 }],
        };
        var fresh = old with { T3 = null, Children = [old.Children[0] with { T3 = null }] };

        var carried = AgentWorker.CarryT3(fresh, old);

        Assert.Same(t3, carried.T3);
        Assert.Same(t3, carried.Children[0].T3);
        Assert.Null(AgentWorker.CarryT3(fresh, null).T3); // a new entry: nothing to carry
    }
}
