using DevDash.Contracts;
using DevDash.Core;
using DevDash.Core.Git;

namespace DevDash.Hub.Services;

/// <summary>
/// "Clone here" for a blank cell on the Local page: a hosted repo another machine has, cloned onto a
/// machine that does not have it.
/// </summary>
/// <param name="Remote">The remote it is cloned from: a URL some machine reports for this repo now.</param>
/// <param name="Path">The proposed folder: the machine's first scan root and the repo's folder name.</param>
/// <param name="AgentKnowsUrl">The target's own last scan has this URL as a remote, so an agent that only clones URLs it knows accepts it.</param>
/// <param name="Blocked">Why it cannot be queued as things stand. Null when it can.</param>
public sealed record CloneHereOffer(MachineView Machine, string RepoKey, string Name, RemoteInfo Remote, string Path, bool AgentKnowsUrl, string? Blocked)
{
    public AgentAction ActionFor(string path) => AgentAction.CloneInto(path, Remote.Url, Remote.Name);
}

/// <summary>
/// Decides where "Clone here" is offered and checks a clone the hub is asked to queue when there is no
/// removal to undo (PLAN §31). Pure over the snapshots. The agent checks everything again itself
/// (<c>ActionValidator.CloneRefusal</c>): the folder must not exist and must be where it scans, and the URL
/// must be one it knows.
/// </summary>
public static class CloneHere
{
    /// <summary>
    /// The offer for one blank cell, or null when there is nothing to offer: a repo with no hosted remote,
    /// a machine that already has it, or no machine reporting a remote for it.
    /// </summary>
    public static CloneHereOffer? Offer(RepoRow row, MachineView target, IEnumerable<MachineView> machines)
    {
        if (row.Kind != EntryKind.GitRepo || !row.IsHosted || row.Clones.Any(c => SameMachine(c.Machine, target)))
        {
            return null;
        }

        var candidates = RemotesFor(row.Key, machines.Where(m => !SameMachine(m, target)));
        if (candidates.Count == 0)
        {
            return null;
        }

        // A URL the machine already has first; then one its agent's own rule takes (https or ssh, from an owner it has a repo from).
        var known = KnownUrls(target);
        var remote = candidates.FirstOrDefault(r => known.Contains(r.Url))
            ?? candidates.FirstOrDefault(r => CloneSources.SameOwnerAsAny(r.Url, known))
            ?? candidates.FirstOrDefault(r => r.Name == "origin")
            ?? candidates[0];
        var agentKnows = known.Contains(remote.Url);

        var folder = FolderName(row);
        string? blocked = null;
        string path = "";
        if (target.Snapshot.Roots.Count == 0)
        {
            blocked = $"{target.Machine.Hostname} reports no folder it scans, so there is nowhere to clone into.";
        }
        else
        {
            path = Join(target.Snapshot.Roots[0], folder);
            blocked = PathProblem(target, path) ?? UrlProblem(target, remote.Url);
        }

        return new CloneHereOffer(target, row.Key, row.Name, remote, path, agentKnows, blocked);
    }

    /// <summary>
    /// Why the hub will not queue a clone of <paramref name="action"/>'s URL into its folder on
    /// <paramref name="machine"/> when nothing was removed from there, or null. Every rule, so the hub
    /// can never be made to clone a URL that is not already a remote of a repo the dashboard knows:
    /// the URL is a remote some other machine reports now for a hosted repo; the machine has no copy of
    /// that repo; nothing is reported at the folder; the folder is inside one of its scan roots; and its
    /// agent will accept the URL.
    /// </summary>
    public static string? Refusal(MachineView machine, AgentAction action, IEnumerable<MachineView> machines)
    {
        var host = machine.Machine.Hostname;
        var url = action.Url!;
        var path = action.RepoPath!;
        var others = machines.Where(m => !SameMachine(m, machine)).ToList();

        var remote = others.SelectMany(m => RepoIdentity.Flatten(m.Snapshot.Entries))
            .SelectMany(e => e.Git?.Remotes ?? [])
            .FirstOrDefault(r => r.Normalized is not null && string.Equals(r.Url, url, StringComparison.Ordinal));
        if (remote is null)
        {
            return $"Nothing was removed from {path} on {host}, and no other machine has a repo with that remote, so the hub will not ask for it.";
        }

        var key = remote.Normalized!;
        if (RepoIdentity.Flatten(machine.Snapshot.Entries).FirstOrDefault(e => string.Equals(RepoIdentity.PrimaryRemote(e.Git)?.Normalized, key, StringComparison.OrdinalIgnoreCase)) is { } existing)
        {
            return $"Nothing was removed from {path} on {host}, and {host} already has {key} at {existing.Path}.";
        }

        return PathProblem(machine, path) ?? UrlProblem(machine, url);
    }

    /// <summary>Why a clone cannot go into <paramref name="path"/> on that machine, as far as the hub can tell. Null when it can.</summary>
    public static string? PathProblem(MachineView machine, string path)
    {
        var host = machine.Machine.Hostname;
        if (string.IsNullOrWhiteSpace(path) || !IsAbsolute(path) || HasDotSegment(path))
        {
            return "Give a full path, such as one of the folders it scans followed by a name.";
        }

        if (RepoIdentity.Flatten(machine.Snapshot.Entries).FirstOrDefault(e => RepoIdentity.SamePath(e.Path, path)) is { } there)
        {
            return $"{host} already has something at {there.Path}. Choose a folder that does not exist.";
        }

        return Archives.InsideARoot(machine.Snapshot.Roots, path)
            ? null
            : $"{path} is not inside a folder {host} scans ({string.Join(", ", machine.Snapshot.Roots)}).";
    }

    /// <summary>
    /// Why the machine's agent would refuse the URL, or null when it will take it: a URL one of its own
    /// repos has, or, from 0.9.0 (<c>AcceptsCloneHere</c>), an https or ssh URL on a host and under an owner
    /// one of its repos comes from (<see cref="CloneSources"/>, the rule the agent applies itself).
    /// </summary>
    private static string? UrlProblem(MachineView machine, string url)
    {
        var known = KnownUrls(machine);
        if (known.Contains(url))
        {
            return null;
        }

        var host = machine.Machine.Hostname;
        if (machine.Machine.AcceptsCloneHere != true)
        {
            return $"The agent on {host} only clones a URL one of its own repos already uses, so it would refuse this one. Update the agent to one that takes clones of repos your other machines have.";
        }

        if (CloneSources.Owner(url) is not { } owner)
        {
            return $"The agent on {host} only clones over https or ssh from a hosted remote, and {url} is not one. Clone it there by hand.";
        }

        return CloneSources.Owners(known).Contains(owner)
            ? null
            : $"The agent on {host} only clones from a host and owner it already has a repo from, and it has none from {owner}. Clone one repo from {owner} there by hand, and the rest can be cloned from here.";
    }

    /// <summary>Remotes the other machines report for the repo now, most used first: <c>origin</c>'s before others.</summary>
    private static List<RemoteInfo> RemotesFor(string key, IEnumerable<MachineView> machines) =>
        machines.SelectMany(m => RepoIdentity.Flatten(m.Snapshot.Entries))
            .Where(e => e.Git is not null && string.Equals(RepoIdentity.PrimaryRemote(e.Git)?.Normalized, key, StringComparison.OrdinalIgnoreCase))
            .SelectMany(e => e.Git!.Remotes)
            .Where(r => string.Equals(r.Normalized, key, StringComparison.OrdinalIgnoreCase))
            .GroupBy(r => r.Url, StringComparer.Ordinal)
            .OrderByDescending(g => g.Any(r => r.Name == "origin"))
            .ThenByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.OrderBy(r => r.Name != "origin").First())
            .ToList();

    /// <summary>The URLs the machine's last scan has as remotes: what its agent's own list of known remotes holds.</summary>
    private static HashSet<string> KnownUrls(MachineView machine) =>
        RepoIdentity.Flatten(machine.Snapshot.Entries).SelectMany(e => e.Git?.Remotes ?? []).Select(r => r.Url).ToHashSet(StringComparer.Ordinal);

    /// <summary>The folder name the other machines use for the repo's main working tree, most common first; the repo's name otherwise.</summary>
    private static string FolderName(RepoRow row) =>
        row.Clones.Where(c => c.Git is not null && !c.IsLinkedWorktree && c.Container is null)
            .GroupBy(c => c.Entry.Name, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => g.Key)
            .FirstOrDefault() ?? row.Name;

    /// <summary>Joins a scan root and a folder name with the separator the root already uses (a Windows machine's roots have backslashes).</summary>
    public static string Join(string root, string name)
    {
        var separator = root.Contains('\\') && !root.Contains('/') ? '\\' : '/';
        return root.TrimEnd('/', '\\') + separator + name;
    }

    private static bool IsAbsolute(string path) =>
        path.StartsWith('/') || (path.Length >= 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is '\\' or '/');

    private static bool HasDotSegment(string path) =>
        path.Split('/', '\\').Any(s => s is "." or "..");

    private static bool SameMachine(MachineView a, MachineView b) => string.Equals(a.MachineId, b.MachineId, StringComparison.OrdinalIgnoreCase);
}
