using System.Diagnostics;
using DevDash.Agent.Git;
using DevDash.Agent.Toolchains;

namespace DevDash.Core.Tests.Agent;

/// <summary>
/// How <see cref="GitRunner"/> and <see cref="ProcessToolRunner"/> start, stop and read a program (0.9.0): a write
/// is not cut off when the agent stops, a write that must be stopped is asked first, and output a leftover child
/// holds open is not waited for for ever. "git" here is a small shell script in the test's own temp folder, so these
/// run on macOS and Linux only (there is no SIGTERM on Windows either, and no sh to fake git with).
/// </summary>
public sealed class GitProcessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("devdash-gitproc-").FullName;

    /// <summary>A stand-in for git: a shell script that ignores its arguments and runs <paramref name="body"/> in the working directory.</summary>
    private string FakeGit(string body)
    {
        var path = Path.Combine(_root, $"git-{Guid.NewGuid():N}.sh");
        File.WriteAllText(path, "#!/bin/sh\n" + body + "\n");
        File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("755", 8));
        return path;
    }

    private string Folder(string name) => Directory.CreateDirectory(Path.Combine(_root, name)).FullName;

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task A_write_running_when_the_agent_stops_is_left_to_finish()
    {
        var fake = FakeGit("sleep 2\necho done > marker");

        var dir = Folder("write");
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var result = await new GitRunner(fake).ExecuteAsync(dir, ["merge", "--ff-only", "@{u}"], TimeSpan.FromMinutes(1), stopping.Token, write: true);

        Assert.True(stopping.IsCancellationRequested);
        Assert.True(result.Ok, result.StdErr);
        Assert.True(File.Exists(Path.Combine(dir, "marker")), "git was not stopped part-way");
    }

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task A_write_that_outlasts_the_grace_is_stopped_and_the_stop_goes_through()
    {
        var fake = FakeGit("trap 'echo term > marker; exit 143' TERM\nsleep 20 &\nwait");

        var dir = Folder("grace");
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var runner = new GitRunner(fake) { StopGrace = TimeSpan.FromMilliseconds(500) };
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => runner.ExecuteAsync(dir, ["worktree", "prune"], TimeSpan.FromMinutes(1), stopping.Token, write: true));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Equal("term", File.ReadAllText(Path.Combine(dir, "marker")).Trim());
    }

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task A_read_is_stopped_at_once_when_the_agent_stops()
    {
        var fake = FakeGit("sleep 2\necho done > marker");

        var dir = Folder("read");
        using var stopping = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
        var watch = Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new GitRunner(fake).ExecuteAsync(dir, ["log"], TimeSpan.FromMinutes(1), stopping.Token));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(1.8), $"took {watch.Elapsed}");
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        Assert.False(File.Exists(Path.Combine(dir, "marker")));
    }

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task A_write_that_times_out_gets_SIGTERM_first_so_git_can_remove_its_locks()
    {
        var fake = FakeGit("trap 'echo term > marker; exit 143' TERM\nsleep 20 &\nwait");

        var dir = Folder("term");
        var result = await new GitRunner(fake).ExecuteAsync(dir, ["merge", "--ff-only", "@{u}"], TimeSpan.FromMilliseconds(500), CancellationToken.None, write: true);

        Assert.True(result.TimedOut);
        Assert.Equal("term", File.ReadAllText(Path.Combine(dir, "marker")).Trim());
    }

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task A_write_killed_part_way_names_the_lock_file_it_left()
    {
        // Ignores SIGTERM, as a git stuck in a system call might: it is killed, and the lock stays.
        var fake = FakeGit("trap '' TERM\ntouch .git/index.lock\nsleep 20");

        var dir = Folder("lock");
        Directory.CreateDirectory(Path.Combine(dir, ".git"));
        var runner = new GitRunner(fake) { TerminateGrace = TimeSpan.FromMilliseconds(300) };
        var result = await runner.ExecuteAsync(dir, ["worktree", "remove", "--", "/x"], TimeSpan.FromMilliseconds(700), CancellationToken.None, write: true);

        Assert.True(result.TimedOut);
        Assert.Contains(Path.Combine(dir, ".git", "index.lock"), result.StdErr);
        Assert.Contains("git status", result.StdErr);
    }

    [Fact]
    public void The_lock_of_a_linked_worktree_is_found_through_its_git_file()
    {
        var main = Folder("main");
        var gitDir = Directory.CreateDirectory(Path.Combine(main, ".git", "worktrees", "feature")).FullName;
        var linked = Folder("feature");
        File.WriteAllText(Path.Combine(linked, ".git"), $"gitdir: {gitDir}\n");

        Assert.Null(GitRunner.LeftoverLock(linked));
        File.WriteAllText(Path.Combine(gitDir, "index.lock"), "");
        Assert.Equal(Path.Combine(gitDir, "index.lock"), GitRunner.LeftoverLock(linked));
        Assert.Null(GitRunner.LeftoverLock(main));
        Assert.Null(GitRunner.LeftoverLock(Folder("not-a-repo")));
    }

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task Output_a_leftover_child_holds_open_is_given_up_soon_after_git_exits()
    {
        // The shape of a credential helper daemon, or an ssh ControlPersist master: started by git, outliving it, holding its stdout.
        var fake = FakeGit("sleep 20 &\necho partial\nexit 0");

        var runner = new GitRunner(fake) { DrainTimeout = TimeSpan.FromSeconds(1) };
        var watch = Stopwatch.StartNew();
        var result = await runner.ExecuteAsync(Folder("drain"), ["worktree", "prune"], TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.True(result.OutputAbandoned);
        Assert.False(result.Ok);
        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.Contains("still holds its output", result.StdErr);
    }

    [UnixFact("a shell script stands in for git, and stopping gently is SIGTERM")]
    public async Task Output_that_closes_with_the_program_is_read_in_full()
    {
        var fake = FakeGit("echo all of it\nexit 0");

        var result = await new GitRunner(fake) { DrainTimeout = TimeSpan.FromSeconds(1) }.ExecuteAsync(Folder("full"), ["worktree", "prune"], TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.True(result.Ok, result.StdErr);
        Assert.Equal("all of it", result.StdOut.Trim());
    }

    [UnixFact("/bin/sh starts the child that holds the output")]
    public async Task A_tool_whose_child_holds_its_output_is_not_waited_for_for_ever()
    {
        var runner = new ProcessToolRunner { DrainTimeout = TimeSpan.FromSeconds(1) };
        var watch = Stopwatch.StartNew();
        var result = await runner.RunAsync(new ToolCommand("/bin/sh", ["-c", "sleep 20 & echo started"]), TimeSpan.FromMinutes(1), CancellationToken.None);

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.True(result.OutputAbandoned);
        Assert.False(result.Ok);
        Assert.Equal(0, result.ExitCode);

        var plain = await runner.RunAsync(new ToolCommand("/bin/sh", ["-c", "echo done"]), TimeSpan.FromMinutes(1), CancellationToken.None);
        Assert.True(plain.Ok, plain.StdErr);
        Assert.Equal("done", plain.StdOut.Trim());
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // best effort
        }
    }
}
