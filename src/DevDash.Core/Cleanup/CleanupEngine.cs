using DevDash.Core.Cleanup.Rules;

namespace DevDash.Core.Cleanup;

/// <summary>Runs every rule over a context. Pure: it reads snapshots and returns findings, nothing else.</summary>
public sealed class CleanupEngine
{
    public CleanupEngine(IEnumerable<ICleanupRule>? rules = null)
    {
        Rules = (rules ?? DefaultRules()).ToList();
    }

    public IReadOnlyList<ICleanupRule> Rules { get; }

    public static IReadOnlyList<ICleanupRule> DefaultRules() =>
    [
        new NonGitFolderRule(),
        new StaleWorktreeRule(),
        new MergedBranchRule(),
        new GoneUpstreamRule(),
        new OldUncommittedChangesRule(),
        new UnpushedCommitsRule(),
        new OldStashRule(),
        new UntrackedSecretsRule(),
        new LargeBuildDirsRule(),
        new ToolchainMismatchRule(),
        new VulnerableDependenciesRule(),
        new UntouchedRepoRule(),
        new DivergedAcrossMachinesRule(),
        new RemoteArchivedOrDeletedRule(),
        new StalePullRequestRule(),
        new FailingCiPullRequestRule(),
        new DuplicateClonesRule(),
    ];

    public IReadOnlyList<Finding> Evaluate(CleanupContext context)
    {
        var findings = new List<Finding>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var stale = StaleEntries(context);
        foreach (var rule in Rules)
        {
            foreach (var finding in rule.Evaluate(context))
            {
                if (seen.Add(finding.Fingerprint))
                {
                    findings.Add(WithoutUnsafeFixes(finding, context, stale));
                }
            }
        }

        return findings;
    }

    /// <summary>(machine id, path) of every entry whose git state is from an earlier scan, and since when.</summary>
    private static Dictionary<(string Machine, string Path), DateTimeOffset> StaleEntries(CleanupContext context)
    {
        var stale = new Dictionary<(string, string), DateTimeOffset>();
        foreach (var snapshot in context.Machines)
        {
            foreach (var entry in RepoIdentity.Flatten(snapshot.Entries))
            {
                if (entry.StaleSince is { } since)
                {
                    stale[(snapshot.Machine.MachineId.ToLowerInvariant(), entry.Path)] = since;
                }
            }
        }

        return stale;
    }

    /// <summary>
    /// A Fix command is only offered from current facts. When its machine is offline, or the repository it is
    /// about could not be read in the latest scan, the command is dropped (from the page, from copied scripts,
    /// and so from the Run button) and the explanation says why. Inspect commands stay: they change nothing.
    /// </summary>
    internal static Finding WithoutUnsafeFixes(Finding finding, CleanupContext context, IReadOnlyDictionary<(string Machine, string Path), DateTimeOffset> stale)
    {
        if (!finding.Commands.Any(c => c.Kind == CommandKind.Fix))
        {
            return finding;
        }

        string? why = null;
        var kept = new List<FindingCommand>(finding.Commands.Count);
        foreach (var command in finding.Commands)
        {
            var machine = finding.MachineIdFor(command);
            if (command.Kind == CommandKind.Fix && machine is not null)
            {
                if (context.OfflineMachines.Contains(machine))
                {
                    why ??= $" No fix is offered: {finding.MachineNameFor(command) ?? machine} has not reported recently, so this is from an old scan.";
                    continue;
                }

                if (finding.Path is { } path && stale.TryGetValue((machine.ToLowerInvariant(), path), out var since))
                {
                    why ??= $" No fix is offered: the latest scan could not read this repository, so this is its state as of {since.UtcDateTime:yyyy-MM-dd HH:mm} UTC.";
                    continue;
                }
            }

            kept.Add(command);
        }

        return why is null ? finding : finding with { Commands = kept, Explanation = finding.Explanation + why };
    }
}
