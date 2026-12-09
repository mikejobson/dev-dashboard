using System.Globalization;
using System.Text;
using DevDash.Contracts;
using DevDash.Core.Git;

namespace DevDash.Agent.Scanning;

/// <summary>
/// Every local branch, remote-tracking ref and tag of a repository from one
/// <c>git for-each-ref --format=&lt;Format&gt; refs/heads refs/remotes refs/tags</c> (§29).
/// <para>
/// Before 0.9.0 the scan listed the same refs up to seven times per working tree, each in its own process: the
/// branches, the tags, the remote branches, the graph's and the heatmap's cache keys, <c>origin/HEAD</c>, the
/// <c>develop</c> check and the squash check's trunk. Each of those reads the same ref store, and every fact it
/// gave is a field of one ref in this listing, so they are now worked out from it. Nothing is cached: it is read
/// afresh in every scan, and it is one consistent reading where there were seven at slightly different moments.
/// Where the listing cannot answer exactly as the old call did (a dangling <c>origin/HEAD</c>, which
/// <c>for-each-ref</c> leaves out, or a ref that is not a commit) the caller runs the old call.
/// </para>
/// </summary>
public sealed class RefListing
{
    private const char Sep = '\u001f';

    public const string Format =
        "%(refname)%1f%(objectname)%1f%(objecttype)%1f%(symref)%1f%(refname:short)%1f%(upstream:short)%1f%(upstream:track)%1f%(committerdate:iso8601-strict)%1f%(HEAD)%1f%(contents:subject)";

    /// <summary>The arguments that list them.</summary>
    public static readonly string[] Args = ["for-each-ref", "--format=" + Format, "refs/heads", "refs/remotes", "refs/tags"];

    /// <summary>One ref, in git's order (by full name).</summary>
    public sealed record Ref(string Name, string Sha, string Type, string? Symref, string Short, string Upstream, string Track, string Date, string Head, string Subject);

    private RefListing(IReadOnlyList<Ref> refs)
    {
        Refs = refs;
        _byName = refs.GroupBy(r => r.Name, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
    }

    private readonly Dictionary<string, Ref> _byName;

    public IReadOnlyList<Ref> Refs { get; }

    public static RefListing Parse(string output)
    {
        var refs = new List<Ref>();
        foreach (var raw in output.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var f = raw.TrimEnd('\r').Split(Sep);
            if (f.Length < 10 || !f[0].StartsWith("refs/", StringComparison.Ordinal))
            {
                continue;
            }

            refs.Add(new Ref(f[0], f[1], f[2], f[3].Length == 0 ? null : f[3], f[4], f[5], f[6], f[7], f[8], string.Join(Sep, f.Skip(9))));
        }

        return new RefListing(refs);
    }

    public Ref? Find(string fullName) => _byName.GetValueOrDefault(fullName);

    /// <summary>The local branches, as <see cref="ForEachRefParser.Format"/> would have printed them, parsed by the same parser.</summary>
    public IReadOnlyList<BranchInfo> Branches() =>
        ForEachRefParser.Parse(Lines(r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal), r =>
            string.Join(Sep, r.Short, r.Sha, r.Upstream, r.Track, r.Date, r.Head, r.Subject)));

    /// <summary>The tags, by name, with the object each points at (the tag object for an annotated tag).</summary>
    public IReadOnlyList<(string Name, string Sha)> Tags() =>
        Refs.Where(r => r.Name.StartsWith("refs/tags/", StringComparison.Ordinal)).Select(r => (r.Name["refs/tags/".Length..], r.Sha)).ToList();

    /// <summary>
    /// Exactly what <c>for-each-ref --format=%(objectname)%1f%(refname)%1f%(refname:short) refs/heads refs/remotes</c>
    /// prints: the commit graph's cache key and ref names.
    /// </summary>
    public string GraphText() =>
        Lines(r => r.Name.StartsWith("refs/heads/", StringComparison.Ordinal) || r.Name.StartsWith("refs/remotes/", StringComparison.Ordinal),
            r => string.Join(Sep, r.Sha, r.Name, r.Short));

    /// <summary>Exactly what <c>for-each-ref --format="%(objectname) %(refname)" refs/heads refs/remotes refs/tags</c> prints: the heatmap's cache key.</summary>
    public string ActivityText() => Lines(_ => true, r => $"{r.Sha} {r.Name}");

    /// <summary>
    /// What <c>symbolic-ref --short refs/remotes/origin/HEAD</c> prints, from the listing. Null when the listing
    /// cannot tell (origin/HEAD missing, dangling or not symbolic): the caller asks git, as before.
    /// </summary>
    public string? OriginHead()
    {
        if (Find("refs/remotes/origin/HEAD") is not { Symref: { } target })
        {
            return null;
        }

        return Shorten(target);
    }

    /// <summary>
    /// A full ref name shortened the way git's <c>--short</c> does for the names that matter here: the shortest
    /// form that does not name something else first (a local branch or tag of the same name wins over a remote
    /// branch in git's lookup order, so then the <c>remotes/</c> form is used).
    /// </summary>
    internal string Shorten(string fullName)
    {
        foreach (var (prefix, keep) in (ReadOnlySpan<(string, string)>)[("refs/heads/", ""), ("refs/remotes/", "remotes/"), ("refs/tags/", "tags/")])
        {
            if (!fullName.StartsWith(prefix, StringComparison.Ordinal))
            {
                continue;
            }

            var shortName = fullName[prefix.Length..];
            var shadowed = prefix switch
            {
                "refs/remotes/" => Find("refs/heads/" + shortName) is not null || Find("refs/tags/" + shortName) is not null,
                "refs/heads/" => Find("refs/tags/" + shortName) is not null,
                _ => false,
            };
            return shadowed ? (keep.Length > 0 ? keep + shortName : fullName["refs/".Length..]) : shortName;
        }

        return fullName;
    }

    /// <summary>The commit a full ref name points at, when it is in the listing and is a commit.</summary>
    public string? CommitOf(string fullName) =>
        Find(fullName) is { Type: "commit" } found && CommitLogParser.IsSha(found.Sha) ? found.Sha : null;

    /// <summary>A ref's committer time as Unix seconds (<c>log -1 --format=%ct</c>), when it is a commit in the listing.</summary>
    public long? CommitTime(string fullName) =>
        Find(fullName) is { Type: "commit" } found && DateTimeOffset.TryParse(found.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            ? date.ToUnixTimeSeconds()
            : null;

    /// <summary>
    /// The remote-tracking branches but <c>*/HEAD</c> and other symbolic refs, newest commit first, as the old
    /// <c>for-each-ref --sort=-committerdate</c> gave them.
    /// </summary>
    public IReadOnlyList<RemoteBranchInfo> RemoteBranches(IReadOnlyList<RemoteInfo> remotes)
    {
        const string prefix = "refs/remotes/";
        var names = remotes.Select(r => r.Name).Distinct(StringComparer.Ordinal).OrderByDescending(n => n.Length).ToList();
        return Refs
            .Where(r => r.Name.StartsWith(prefix, StringComparison.Ordinal) && r.Symref is null && !r.Name.EndsWith("/HEAD", StringComparison.Ordinal) && CommitLogParser.IsSha(r.Sha))
            .Select(r => (Ref: r, Date: DateTimeOffset.TryParse(r.Date, CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : (DateTimeOffset?)null))
            .OrderByDescending(r => r.Date ?? DateTimeOffset.MinValue)
            .ThenBy(r => r.Ref.Name, StringComparer.Ordinal)
            .Take(RemoteBranchInfo.MaxCount)
            .Select(r =>
            {
                var name = r.Ref.Name[prefix.Length..];
                return new RemoteBranchInfo
                {
                    Name = name,
                    Remote = names.FirstOrDefault(n => name.StartsWith(n + "/", StringComparison.Ordinal)),
                    Sha = r.Ref.Sha,
                    Date = r.Date,
                };
            })
            .ToList();
    }

    private string Lines(Func<Ref, bool> include, Func<Ref, string> line)
    {
        var text = new StringBuilder();
        foreach (var r in Refs.Where(include))
        {
            text.Append(line(r)).Append('\n');
        }

        return text.ToString();
    }
}
