using DevDash.Agent;
using DevDash.Agent.Git;
using DevDash.Agent.GitOps;
using DevDash.Agent.Scanning;
using DevDash.Contracts;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace DevDash.Core.Tests.Agent;

/// <summary>What git is in the middle of in a working tree (PLAN §31): marker files in its git folder, and a leftover index.lock.</summary>
public sealed class InProgressTests : IDisposable
{
    private readonly string _gitDir = Directory.CreateTempSubdirectory("devdash-gitdir-").FullName;

    public void Dispose() => Directory.Delete(_gitDir, recursive: true);

    [Theory]
    [InlineData(null, null)]
    [InlineData("MERGE_HEAD", GitOperationState.Merge)]
    [InlineData("CHERRY_PICK_HEAD", GitOperationState.CherryPick)]
    [InlineData("REVERT_HEAD", GitOperationState.Revert)]
    [InlineData("BISECT_LOG", GitOperationState.Bisect)]
    [InlineData("rebase-merge/", GitOperationState.Rebase)]
    [InlineData("rebase-apply/", GitOperationState.Rebase)]
    [InlineData("rebase-apply/applying", GitOperationState.Am)]
    public void Each_operation_is_read_from_its_marker(string? marker, string? expected)
    {
        if (marker is not null)
        {
            var path = Path.Combine(_gitDir, marker.TrimEnd('/'));
            if (marker.EndsWith('/'))
            {
                Directory.CreateDirectory(path);
            }
            else
            {
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, "x");
            }
        }

        var state = InProgressCollector.Collect(_gitDir);

        Assert.Equal(expected, state?.Operation);
        Assert.Null(state?.IndexLockSince);
    }

    [Fact]
    public void A_lock_is_reported_with_when_it_was_written()
    {
        var lockFile = Path.Combine(_gitDir, "index.lock");
        File.WriteAllText(lockFile, "");
        var written = new DateTime(2026, 11, 30, 8, 0, 0, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(lockFile, written);

        var state = InProgressCollector.Collect(_gitDir)!;

        Assert.False(state.HasOperation);
        Assert.Equal(new DateTimeOffset(written), state.IndexLockSince);
    }

    [Fact]
    public void A_folder_that_is_not_there_reports_nothing() =>
        Assert.Null(InProgressCollector.Collect(Path.Combine(_gitDir, "missing")));

    [Fact]
    public async Task The_scan_reports_an_unfinished_merge_and_a_worktree_without_one()
    {
        using var repo = TempRepo.Create("widget");
        repo.Commit("a.txt", "one", "first");
        repo.Git("checkout", "-q", "-b", "side");
        repo.Commit("b.txt", "two", "side work");
        repo.Git("checkout", "-q", "main");
        repo.Commit("c.txt", "three", "main work");
        repo.Git("worktree", "add", "-q", Path.Combine(repo.Root, "widget-wt"), "-b", "other");
        repo.Git("merge", "--no-ff", "--no-commit", "side");

        var options = new Options(new AgentOptions { Roots = [repo.Root], MachineId = "test" });
        var git = new GitRunner();
        var scanner = new RepoScanner(git, new FetchService(git, options, NullLogger<FetchService>.Instance), options);

        var main = await scanner.ScanAsync(repo.Path, allowFetch: false, CancellationToken.None);
        var linked = await scanner.ScanAsync(Path.Combine(repo.Root, "widget-wt"), allowFetch: false, CancellationToken.None);

        Assert.Equal(GitOperationState.Merge, main.InProgress?.Operation);
        Assert.Null(linked.InProgress); // the merge is the main working tree's, not its worktree's
        Assert.Null(main.InProgress!.IndexLockSince); // the scan's own git calls leave no lock behind
    }

    private sealed class Options(AgentOptions value) : IOptionsMonitor<AgentOptions>
    {
        public AgentOptions CurrentValue => value;

        public AgentOptions Get(string? name) => value;

        public IDisposable? OnChange(Action<AgentOptions, string?> listener) => null;
    }
}
