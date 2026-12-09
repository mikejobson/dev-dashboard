namespace DevDash.Core.Git;

/// <summary>
/// Which hosted URLs a machine takes a clone from when none of its own repositories has that URL
/// (PLAN §31, "Clone here"): only one on a host, and under an owner, that a repository it already scans
/// comes from. The machine's owner chose to work with that owner there; the hub cannot name any other.
/// The agent applies the rule, and the hub applies the same one so that it never queues a clone the agent
/// would refuse.
/// </summary>
public static class CloneSources
{
    /// <summary>
    /// Lower-cased <c>host/owner</c> of a hosted remote reached over https or ssh (the <c>git@host:path</c>
    /// form included), where owner is everything before the repository's own name: <c>github.com/acme</c>,
    /// <c>dev.azure.com/org/project</c>. Null for anything else: a local path, plain http, git://, a URL
    /// with a space or a <c>..</c> in it, or one that would read as an option.
    /// </summary>
    public static string? Owner(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.StartsWith('-') || url.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
        {
            return null;
        }

        var scheme = url.IndexOf("://", StringComparison.Ordinal);
        if (scheme >= 0 && !(url[..scheme].Equals("https", StringComparison.OrdinalIgnoreCase) || url[..scheme].Equals("ssh", StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        if (RemoteUrlNormalizer.Normalize(url) is not { } identity)
        {
            return null;
        }

        var segments = identity.Path.Split('/');
        if (segments.Length < 2 || segments.Any(s => s.Length == 0 || s is "." or ".." || s.StartsWith(':')))
        {
            return null;
        }

        return $"{identity.Host}/{string.Join('/', segments[..^1])}".ToLowerInvariant();
    }

    /// <summary>The owners (<see cref="Owner"/>) a set of remote URLs come from.</summary>
    public static HashSet<string> Owners(IEnumerable<string> urls) =>
        urls.Select(Owner).OfType<string>().ToHashSet(StringComparer.Ordinal);

    /// <summary>True when <paramref name="url"/> has an owner and one of <paramref name="knownUrls"/> comes from the same one.</summary>
    public static bool SameOwnerAsAny(string url, IEnumerable<string> knownUrls) =>
        Owner(url) is { } owner && Owners(knownUrls).Contains(owner);
}
