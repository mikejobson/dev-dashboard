using DevDash.Core.Safety;
using static DevDash.Core.Cleanup.RuleHelpers;

namespace DevDash.Core.Cleanup.Rules;

/// <summary>Repos with no commits and no file changes for a long time.</summary>
/// <remarks>
/// Whether the local copy can go is <see cref="RepoSafety"/>'s verdict, the same one the Safety page and
/// the agent's removal use. This rule never suggests deleting the folder itself: removal goes through the
/// Safety page, where the agent fetches, checks again and moves the folder to the trash.
/// </remarks>
public sealed class UntouchedRepoRule : ICleanupRule
{
    public string Id => "untouched-repo";
    public string Title => TitleFor(new CleanupOptions());

    public string TitleFor(CleanupOptions options) => $"Repos untouched for more than {Span(options.UntouchedDays)}";
    public string Description => "No commits and no file changes for a long time. A candidate to archive, or to remove from the Safety page once everything is pushed.";

    public IEnumerable<Finding> Evaluate(CleanupContext context)
    {
        foreach (var repo in context.Repositories())
        {
            var git = repo.Git;
            DateTimeOffset?[] dates = [repo.Entry.LastModified, git.LastCommit?.Date, .. git.Branches.Select(b => b.LastCommitDate)];
            var newest = dates.Where(d => d is not null).Max();
            if (newest is not { } last)
            {
                continue;
            }

            var days = DaysSince(context.Now, last);
            if (days < context.Options.UntouchedDays)
            {
                continue;
            }

            var safety = RepoSafety.Assess(repo.Entry, context.Now, includeRepository: repo.Main is null);
            var verdict = safety.Verdict switch
            {
                SafetyVerdict.Safe => "The safety check finds nothing here that exists only on this machine. To remove the local copy, use Remove on the Safety page: the agent fetches, checks again and moves it to the trash.",
                SafetyVerdict.SafeWithCaveats => "Everything git knows about is on a remote, but there are ignored files that would be lost. The Safety page lists them and asks about each before removing anything.",
                SafetyVerdict.Unclear => "The safety check cannot call it safe to remove: " + FirstReasons(safety) + ". The Safety page says more.",
                _ => "It still has work that exists only here: " + FirstReasons(safety) + ". Check that first.",
            };
            yield return this.ForClone(repo, FindingSeverity.Low,
                $"{repo.Entry.Name}: untouched for {days / 30} months",
                $"Nothing has changed here since {last:yyyy-MM-dd}. " + verdict,
                [
                    Inspect("Local state", GitCmd(repo.Entry.Path, "status --short --branch --untracked-files=all --ignored")),
                    Inspect("Commits that were never pushed", GitCmd(repo.Entry.Path, "log --branches --not --remotes --oneline")),
                ]).ActiveAt(last);
        }
    }

    private static string FirstReasons(SafetyAssessment safety)
    {
        var shown = safety.Reasons.Where(r => r.Effect != SafetyEffect.Caveat).Take(2).Select(r => r.Text).ToList();
        return shown.Count == 0 ? "see the Safety page" : string.Join("; ", shown);
    }
}
