using System.Text.Json;
using System.Text.Json.Serialization;

namespace DevDash.Contracts;

/// <summary>
/// Version of the snapshot wire format. Bump <see cref="Version"/> only for a breaking change, and
/// raise <see cref="MinSupportedVersion"/> one release later, so a hub always accepts the agents of
/// the release before it: agents update one at a time, and one that has not updated yet must not be
/// locked out. Adding an optional field is not a breaking change: both sides ignore fields they do
/// not know and treat a missing one as "unknown" (see <see cref="MachineInfo.UpdateMode"/>).
/// </summary>
public static class SnapshotSchema
{
    /// <summary>What this build writes.</summary>
    public const int Version = 1;

    /// <summary>The oldest format a hub of this build still accepts.</summary>
    public const int MinSupportedVersion = 1;

    public static bool IsSupported(int version) => version is >= MinSupportedVersion and <= Version;

    /// <summary>Serializer options shared by agent and hub.</summary>
    public static JsonSerializerOptions JsonOptions { get; } = Create(indented: false);

    public static JsonSerializerOptions IndentedJsonOptions { get; } = Create(indented: true);

    private static JsonSerializerOptions Create(bool indented)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
        {
            WriteIndented = indented,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        };
        options.Converters.Add(new JsonStringEnumConverter());
        return options;
    }
}

/// <summary>Everything one agent knows about one machine at one point in time.</summary>
public sealed record MachineSnapshot
{
    public int SchemaVersion { get; init; } = SnapshotSchema.Version;
    public required MachineInfo Machine { get; init; }
    public DateTimeOffset ScannedAt { get; init; }
    public long ScanDurationMs { get; init; }
    public IReadOnlyList<string> Roots { get; init; } = [];
    public IReadOnlyList<DevEntry> Entries { get; init; } = [];

    /// <summary>
    /// What the last full scan cost and what went wrong in it: the slowest entries, the commands that took the
    /// most time, the last scan error. A handful of rows, never a log. Null from agents before 0.9.0.
    /// </summary>
    public ScanHealth? Health { get; init; }
}

/// <summary>A compact account of one full scan (§29). Every list is capped at <see cref="MaxRows"/>.</summary>
public sealed record ScanHealth
{
    /// <summary>Most rows in each list.</summary>
    public const int MaxRows = 5;

    /// <summary>When the full scan this describes started. Rescans of single entries in between do not change it.</summary>
    public DateTimeOffset ScannedAt { get; init; }

    /// <summary>How long it took, end to end.</summary>
    public long DurationMs { get; init; }

    /// <summary>How many entries were scanned side by side (<c>Agent:MaxParallelism</c>).</summary>
    public int Parallelism { get; init; }

    /// <summary>How many git processes the scan started, and how many of them timed out.</summary>
    public int GitCalls { get; init; }

    public int GitTimeouts { get; init; }

    /// <summary>Entries that timed out in the parallel pass and were scanned again on their own afterwards.</summary>
    public int Retried { get; init; }

    /// <summary>The top-level entries that took longest, slowest first.</summary>
    public IReadOnlyList<EntryCost> SlowestEntries { get; init; } = [];

    /// <summary>The commands and steps that took the most time across the whole scan, added up, costliest first.</summary>
    public IReadOnlyList<CommandCost> Commands { get; init; } = [];

    /// <summary>The last time a full scan failed outright, and why. Kept after later scans succeed; compare with <see cref="ScannedAt"/>.</summary>
    public string? LastError { get; init; }

    public DateTimeOffset? LastErrorAt { get; init; }
}

/// <summary>One entry's share of a scan.</summary>
public sealed record EntryCost
{
    public required string Path { get; init; }
    public long Ms { get; init; }

    /// <summary>Git processes started for it (with its worktrees, for a worktree folder).</summary>
    public int GitCalls { get; init; }

    public int GitTimeouts { get; init; }
}

/// <summary>
/// One command or step, added up over a scan: <c>git status</c>, <c>git log</c>, <c>tree walk</c>, <c>t3 thread list</c>.
/// Times are wall-clock per call, so with several entries scanned at once they add up to more than the scan took.
/// </summary>
public sealed record CommandCost
{
    public required string Name { get; init; }
    public int Calls { get; init; }
    public long TotalMs { get; init; }
    public long MaxMs { get; init; }
    public int TimedOut { get; init; }
}

public sealed record MachineInfo
{
    /// <summary>Stable id for the machine (defaults to the lower-cased host name).</summary>
    public required string MachineId { get; init; }
    public required string Hostname { get; init; }
    public string Os { get; init; } = "";
    public string? OsDescription { get; init; }
    public string? TailscaleName { get; init; }
    public string? TailscaleIp { get; init; }
    public string AgentVersion { get; init; } = "";

    /// <summary>
    /// True when this agent is configured to run allowlisted actions queued from the dashboard
    /// (<c>Agent:Actions:Enabled</c>). Off unless the machine's owner turned it on.
    /// </summary>
    public bool ActionsEnabled { get; init; }

    /// <summary>
    /// The agent's <c>Agent:Updates:Mode</c>: one of <see cref="AgentUpdateModes"/>. Null from an agent
    /// that predates self-update (0.1.x): the hub then offers no Update button, and that machine needs
    /// one reinstall.
    /// </summary>
    public string? UpdateMode { get; init; }

    /// <summary>
    /// True when this agent checks the hub for requests and knows the Refresh action, so the dashboard
    /// can ask it to rescan one entry now. False from agents before 0.5.0, and from an agent with both
    /// actions and updates switched off, which only reports.
    /// </summary>
    public bool AcceptsRefresh { get; init; }

    /// <summary>
    /// True when this agent knows the RemoveProject action and has actions on: it can move a project the
    /// safety analysis calls safe to the trash. False from agents before 0.6.0, which could not read the request.
    /// </summary>
    public bool AcceptsRemoveProject { get; init; }

    /// <summary>True when this agent knows the Clone action and has actions on: it can put a removed project back.</summary>
    public bool AcceptsClone { get; init; }

    /// <summary>True when this agent knows the CleanBuildDirs action and has actions on: it can delete build output.</summary>
    public bool AcceptsCleanBuildDirs { get; init; }

    /// <summary>True when this agent knows the PullFastForward action and has actions on: it can fast-forward a branch.</summary>
    public bool AcceptsPull { get; init; }

    /// <summary>How the agent's most recent self-update went, including a roll back. Null when it has never updated itself.</summary>
    public AgentUpdateReport? LastUpdate { get; init; }

    /// <summary>
    /// The SDKs and runtimes installed on this machine, collected at start and every few hours. Null from
    /// an agent that predates it (before 0.6.0) or has <c>Agent:Toolchains:Enabled</c> off: the hub then
    /// says nothing about whether a repo's pinned version is installed there.
    /// </summary>
    public ToolchainInventory? Toolchains { get; init; }

    /// <summary>
    /// Whether this agent runs the slow dependency checks (<c>Agent:Dependencies:Enabled</c>). Null from
    /// an agent that predates them.
    /// </summary>
    public bool? DependencyChecks { get; init; }

    /// <summary>
    /// Whether T3 Code's CLI is on this machine (<c>Agent:T3:Enabled</c>, on by default). Null from an agent
    /// that predates it (before 0.7.0) or has the T3 integration off.
    /// </summary>
    public T3Info? T3 { get; init; }

    /// <summary>
    /// True when this agent knows the OpenInT3 and StartT3Thread actions, has actions on, and found T3 Code's
    /// CLI. False from agents before 0.7.0, which could not read the request.
    /// </summary>
    public bool AcceptsT3 { get; init; }

    /// <summary>
    /// Whether this agent starts T3 Code threads asked for from the hub (<c>Agent:T3:AllowStartFromHub</c>, off by
    /// default): a thread runs a prompt the hub sends, usually with full access to the machine. Null from an older
    /// agent, which took them whenever <see cref="AcceptsT3"/> was true. Opening a repository in T3 does not need it.
    /// </summary>
    public bool? AcceptsStartT3Thread { get; init; }

    /// <summary>The developer caches outside the repositories (§21), measured every few hours. Null from an agent before 0.8.0 or with <c>Agent:Disk:Enabled</c> off.</summary>
    public DiskReport? Disk { get; init; }

    /// <summary>Listening development servers (§21), as of this scan. Null from an agent before 0.8.0 or with <c>Agent:DevServers:Enabled</c> off.</summary>
    public DevServerReport? DevServers { get; init; }

    /// <summary>True when this agent knows the CleanCache action, has actions on and the disk report on.</summary>
    public bool AcceptsCleanCache { get; init; }

    /// <summary>True when this agent knows the StopDevServer action, has actions on and the dev server list on.</summary>
    public bool AcceptsStopDevServer { get; init; }
    /// <summary>
    /// Where this agent archives projects, with free space and whether it can write there. Null when
    /// <c>Agent:Archive:Folder</c> is not set, and from agents before 0.8.0.
    /// </summary>
    public ArchiveInfo? Archive { get; init; }

    /// <summary>True when this agent knows the ArchiveProject action, has actions on, and its archive folder is there and writable.</summary>
    public bool AcceptsArchiveProject { get; init; }

    /// <summary>True when this agent knows the RestoreArchive action, has actions on, and has an archive folder it can read.</summary>
    public bool AcceptsRestoreArchive { get; init; }

    /// <summary>
    /// True when this agent will run a Clone of a hosted repo that another machine reports, into a free
    /// folder it scans (the Local page's "Clone here"), not only a URL one of its own repositories or its
    /// removal log already has: it also takes an https or ssh URL on the same host and under the same owner
    /// as a repository it scans. Null from agents through 0.8.x, which clone only URLs they know: the hub
    /// then offers "Clone here" only where the machine's own scan already has that URL as a remote.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? AcceptsCloneHere { get; init; }
}

/// <summary>The names used for <see cref="InstalledToolchain.Tool"/> and <see cref="ToolchainPin.Tool"/>.</summary>
public static class ToolNames
{
    public const string Dotnet = "dotnet";
    public const string Node = "node";
    public const string Python = "python";
    public const string Go = "go";
    public const string Rust = "rust";
    public const string Java = "java";

    /// <summary>What a person calls it.</summary>
    public static string Display(string tool) => tool switch
    {
        Dotnet => ".NET SDK",
        Node => "Node",
        Python => "Python",
        Go => "Go",
        Rust => "Rust",
        Java => "Java",
        _ => tool,
    };
}

/// <summary>What is installed on a machine, as far as the agent could find out without a shell.</summary>
public sealed record ToolchainInventory
{
    public DateTimeOffset CollectedAt { get; init; }
    public IReadOnlyList<InstalledToolchain> Tools { get; init; } = [];

    public InstalledToolchain? Find(string tool) => Tools.FirstOrDefault(t => string.Equals(t.Tool, tool, StringComparison.OrdinalIgnoreCase));
}

/// <summary>One tool and every version of it found on the machine.</summary>
public sealed record InstalledToolchain
{
    /// <summary>One of <see cref="ToolNames"/>.</summary>
    public required string Tool { get; init; }

    /// <summary>The version the tool itself reports when run (<c>node --version</c>). Null when only a version manager's folders were found.</summary>
    public string? Active { get; init; }

    /// <summary>Every version found, <see cref="Active"/> included, without a leading <c>v</c>. For .NET these are the SDKs.</summary>
    public IReadOnlyList<string> Versions { get; init; } = [];

    /// <summary>Version managers whose folders were found: <c>nvm</c>, <c>fnm</c>, <c>volta</c>, <c>pyenv</c>, <c>asdf</c>, <c>mise</c>.</summary>
    public IReadOnlyList<string> Managers { get; init; } = [];
}

/// <summary>A version a repository asks for, exactly as its file says it.</summary>
public sealed record ToolchainPin
{
    /// <summary>One of <see cref="ToolNames"/>.</summary>
    public required string Tool { get; init; }

    /// <summary>
    /// The version or range as written: <c>10.0.100</c>, <c>&gt;=18</c>, <c>lts/iron</c>, <c>3.12</c>. From
    /// <c>.tool-versions</c> it may be several versions separated by spaces: any of them will do.
    /// </summary>
    public required string Version { get; init; }

    /// <summary>Where it was read: <c>global.json</c>, <c>.nvmrc</c>, <c>.node-version</c>, <c>package.json engines.node</c>, <c>package.json volta.node</c>, <c>.python-version</c>, <c>.tool-versions</c>.</summary>
    public required string Source { get; init; }

    /// <summary><c>global.json</c> only: <c>sdk.rollForward</c> as written. Null when the file does not set it (the SDK then uses <c>latestPatch</c>).</summary>
    public string? RollForward { get; init; }

    /// <summary><c>global.json</c> only: <c>sdk.allowPrerelease</c> when the file sets it.</summary>
    public bool? AllowPrerelease { get; init; }
}

/// <summary>
/// What the package tools said about a repository's dependencies, the last time the agent asked them
/// (once a day by default). Counts and a few names only: never the tools' full output.
/// </summary>
public sealed record DependencyHealth
{
    /// <summary>Most package names sent in any one list.</summary>
    public const int MaxNames = 10;

    public DateTimeOffset CheckedAt { get; init; }
    public IReadOnlyList<DependencyReport> Reports { get; init; } = [];

    [JsonIgnore]
    public int Critical => Reports.Sum(r => r.Vulnerable?.Critical ?? 0);

    [JsonIgnore]
    public int High => Reports.Sum(r => r.Vulnerable?.High ?? 0);

    [JsonIgnore]
    public int VulnerableTotal => Reports.Sum(r => r.Vulnerable?.Total ?? 0);

    [JsonIgnore]
    public int OutdatedTotal => Reports.Sum(r => r.Outdated ?? 0);
}

/// <summary>One ecosystem in one repository.</summary>
public sealed record DependencyReport
{
    public const string NuGet = "nuget";
    public const string Npm = "npm";

    /// <summary><see cref="NuGet"/> or <see cref="Npm"/>.</summary>
    public required string Ecosystem { get; init; }

    /// <summary>The file the tool was pointed at, relative to the repository: <c>App.sln</c>, <c>package-lock.json</c>.</summary>
    public string? Target { get; init; }

    /// <summary>Packages with a known vulnerability, by severity. Null when that check did not run or failed; <see cref="Skipped"/> says why.</summary>
    public SeverityCounts? Vulnerable { get; init; }

    /// <summary>The worst of them, most severe first, at most <see cref="DependencyHealth.MaxNames"/>.</summary>
    public IReadOnlyList<VulnerablePackage> TopVulnerable { get; init; } = [];

    /// <summary>How many packages have a newer version. Null when that check did not run or failed.</summary>
    public int? Outdated { get; init; }

    /// <summary>Some of them, at most <see cref="DependencyHealth.MaxNames"/>.</summary>
    public IReadOnlyList<OutdatedPackage> TopOutdated { get; init; } = [];

    /// <summary>Why a check was skipped, in a few words: "not restored", "timed out", "the package source could not be reached".</summary>
    public string? Skipped { get; init; }
}

public sealed record SeverityCounts
{
    public int Critical { get; init; }
    public int High { get; init; }
    public int Moderate { get; init; }
    public int Low { get; init; }

    [JsonIgnore]
    public int Total => Critical + High + Moderate + Low;
}

public sealed record VulnerablePackage
{
    public required string Name { get; init; }
    public string? Version { get; init; }

    /// <summary><c>critical</c>, <c>high</c>, <c>moderate</c> or <c>low</c>.</summary>
    public string Severity { get; init; } = "";

    /// <summary>Advisory ids, e.g. <c>GHSA-xxxx-xxxx-xxxx</c>. At most three per package.</summary>
    public IReadOnlyList<string> Advisories { get; init; } = [];
}

public sealed record OutdatedPackage
{
    public required string Name { get; init; }
    public string? Current { get; init; }
    public string? Latest { get; init; }
}

/// <summary>
/// Commits per day for the last year, across every branch and remote-tracking ref of one repository.
/// The day is the commit's author date, in the author's own time zone: the day the work was done,
/// which a rebase does not move. Only days with commits are listed.
/// </summary>
public sealed record CommitActivity
{
    /// <summary><c>yyyy-MM-dd</c> to the number of commits authored that day.</summary>
    public IReadOnlyDictionary<string, int> Days { get; init; } = new Dictionary<string, int>();

    /// <summary>
    /// The same, counting only commits whose author email is the repository's configured
    /// <c>user.email</c>. Null when no <c>user.email</c> is configured there. The email is compared on
    /// the machine and never sent.
    /// </summary>
    public IReadOnlyDictionary<string, int>? Mine { get; init; }
}

/// <summary>The values of <c>Agent:Updates:Mode</c>.</summary>
public static class AgentUpdateModes
{
    /// <summary>The agent never updates itself and refuses update actions.</summary>
    public const string Off = "off";

    /// <summary>The default: the agent updates when asked from the dashboard (or by <c>devdash-agent update</c>), never on its own.</summary>
    public const string Notify = "notify";

    /// <summary>As <see cref="Notify"/>, and the agent also looks for new releases itself and installs them.</summary>
    public const string Auto = "auto";

    /// <summary>Lower-cases and checks a configured value. Null when it is not one of the three.</summary>
    public static string? Normalize(string? mode) => mode?.Trim().ToLowerInvariant() switch
    {
        Off => Off,
        Notify => Notify,
        Auto => Auto,
        _ => null,
    };

    /// <summary>True when an agent reporting this mode accepts an update queued from the dashboard.</summary>
    public static bool AcceptsRequests(string? mode) => Normalize(mode) is Notify or Auto;
}

public static class AgentUpdateOutcomes
{
    /// <summary>The new version started and reported to the hub.</summary>
    public const string Succeeded = "succeeded";

    /// <summary>The new version did not report in, so the agent put the previous one back.</summary>
    public const string RolledBack = "rolledBack";

    /// <summary>The update was abandoned and nothing was left changed.</summary>
    public const string Failed = "failed";
}

/// <summary>The outcome of an agent's last self-update, reported in every snapshot until the next one.</summary>
public sealed record AgentUpdateReport
{
    /// <summary>One of <see cref="AgentUpdateOutcomes"/>.</summary>
    public required string Outcome { get; init; }

    /// <summary>The version the agent was on before the update.</summary>
    public string FromVersion { get; init; } = "";

    /// <summary>The version it tried to move to.</summary>
    public string ToVersion { get; init; } = "";
    public DateTimeOffset At { get; init; }
    public string? Detail { get; init; }
}

public enum EntryKind
{
    GitRepo,
    WorktreeContainer,
    NonGitFolder,
    LooseFile,
}

/// <summary>One top-level entry under a scan root (or a child of a worktree container).</summary>
public sealed record DevEntry
{
    public required string Root { get; init; }
    public required string Name { get; init; }
    public required string Path { get; init; }
    public EntryKind Kind { get; init; }
    public GitState? Git { get; init; }
    public DescriptionInputs? Description { get; init; }
    public SizeInfo? Size { get; init; }
    public FolderSummary? Folder { get; init; }

    /// <summary>Newest file mtime, ignoring .git and build directories.</summary>
    public DateTimeOffset? LastModified { get; init; }

    /// <summary>Entries inside a worktree container.</summary>
    public IReadOnlyList<DevEntry> Children { get; init; } = [];

    /// <summary>Set when the entry could not be scanned completely.</summary>
    public string? Error { get; init; }

    /// <summary>
    /// Set when this scan could not read the repository (git failed or timed out, see <see cref="Error"/>) and
    /// <see cref="Git"/> is the state from the last scan that could, taken at this time. Such state may be out
    /// of date: the hub shows it as stale, never calls it safe to remove, and offers no fix from it. Null for
    /// a fresh scan, and from agents before 0.8.4, which sent the folder as a plain folder instead.
    /// </summary>
    public DateTimeOffset? StaleSince { get; init; }

    /// <summary>How long this entry took to scan, in milliseconds (with its worktrees, for a worktree folder). Null from agents before 0.9.0.</summary>
    public long? ScanMs { get; init; }

    /// <summary>
    /// The tool versions the folder's own files ask for (<c>global.json</c>, <c>.nvmrc</c>,
    /// <c>.python-version</c>…). Null when it pins nothing, and from agents before 0.6.0.
    /// </summary>
    public IReadOnlyList<ToolchainPin>? Pins { get; init; }

    /// <summary>The last dependency check of this repository. Null until one has run, and on machines where they are off.</summary>
    public DependencyHealth? Dependencies { get; init; }

    /// <summary>
    /// The T3 Code project that is this repository's own, with its recent threads. Null when T3 Code is not on
    /// the machine, the repository is in no project of its own, and from agents before 0.7.0.
    /// </summary>
    public T3Project? T3 { get; init; }
}

public sealed record GitState
{
    public string? Branch { get; init; }
    public bool Detached { get; init; }
    public string? HeadSha { get; init; }
    public string? Upstream { get; init; }
    public bool UpstreamGone { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
    public int Staged { get; init; }
    public int Unstaged { get; init; }
    public int Untracked { get; init; }
    public int Conflicted { get; init; }

    /// <summary>Newest mtime among tracked files with uncommitted changes.</summary>
    public DateTimeOffset? NewestTrackedChangeAt { get; init; }

    /// <summary>Newest mtime among untracked files and folders.</summary>
    public DateTimeOffset? NewestUntrackedAt { get; init; }

    /// <summary>
    /// The most recently modified of the changed paths (tracked and untracked), newest first, at most
    /// <see cref="RecentChange.MaxPerRepo"/>: what "Where I left off" shows. Paths as git prints them,
    /// relative to the working tree; never contents. Null when nothing is changed, and from agents before it.
    /// </summary>
    public IReadOnlyList<RecentChange>? RecentChanges { get; init; }

    public CommitInfo? LastCommit { get; init; }
    public string? DefaultBranch { get; init; }

    /// <summary>True when this working tree is a linked worktree of another repository.</summary>
    public bool IsLinkedWorktree { get; init; }

    /// <summary>Absolute path of the shared .git directory. Linked worktrees share it with their main repo.</summary>
    public string? CommonDir { get; init; }

    /// <summary>
    /// For a linked worktree: the path of the main working tree it belongs to, as git reports it.
    /// Null on a main working tree, and from agents before 0.6.0 (the first of <see cref="Worktrees"/> is the same thing).
    /// </summary>
    public string? MainWorktreePath { get; init; }

    /// <summary>When remote-tracking refs were last updated (mtime of FETCH_HEAD).</summary>
    public DateTimeOffset? LastFetchAt { get; init; }

    /// <summary>
    /// How the agent's own fetches of this repository are going: the last one that worked, the last failure and why,
    /// and when it tries again. Null when auto-fetch is off, for a repository with no remote, and from agents before 0.9.0.
    /// </summary>
    public FetchHealth? Fetch { get; init; }

    public IReadOnlyList<RemoteInfo> Remotes { get; init; } = [];
    public IReadOnlyList<BranchInfo> Branches { get; init; } = [];
    public IReadOnlyList<WorktreeInfo> Worktrees { get; init; } = [];
    public IReadOnlyList<StashInfo> Stashes { get; init; } = [];

    /// <summary>
    /// A compact commit graph for the branch map: what is not on the default branch yet, a little of the
    /// default branch for context, and the commits branches fork from. Null from an agent that predates
    /// it (0.3.x and older), and on a linked worktree whose main working tree is scanned as well.
    /// </summary>
    public CommitGraph? Graph { get; init; }

    /// <summary>
    /// What it takes to say whether this working tree holds the only copy of anything: local-only tags,
    /// ignored and secret-looking files, submodules. Null from an agent that predates it (before 0.6.0):
    /// the hub then never calls the repo safe to remove.
    /// </summary>
    public SafetyFacts? Safety { get; init; }

    /// <summary>
    /// Commits per day for the last year. Null from an agent that predates it (before 0.6.0), and on a
    /// linked worktree whose main working tree is scanned as well: they share one history.
    /// </summary>
    public CommitActivity? Activity { get; init; }

    /// <summary>
    /// The repository's remote-tracking branches (<c>refs/remotes</c>, without <c>*/HEAD</c>), newest
    /// commit first, at most <see cref="RemoteBranchInfo.MaxCount"/>: what could be checked out or
    /// started from, including branches nothing here tracks. Null from agents before 0.7.x, and on a
    /// linked worktree whose main working tree is in the same snapshot (they share the refs).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<RemoteBranchInfo>? RemoteBranches { get; init; }

    /// <summary>
    /// A merge, rebase, cherry-pick, revert, <c>git am</c> or bisect left in progress in this working tree, and an
    /// <c>index.lock</c> left behind: read from a few files in its git folder. Null when there is neither, and from
    /// agents before 0.9.0.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public GitOperationState? InProgress { get; init; }

    [JsonIgnore]
    public int DirtyCount => Staged + Unstaged + Conflicted;

    [JsonIgnore]
    public bool IsDirty => DirtyCount > 0;
}

/// <summary>The agent's fetches of one repository (shared by its worktrees). Kept in the agent's memory: a restart starts afresh.</summary>
public sealed record FetchHealth
{
    /// <summary>When a fetch last worked: the agent's own, or FETCH_HEAD's time when that is newer (a fetch made by hand).</summary>
    public DateTimeOffset? LastSuccessAt { get; init; }

    /// <summary>When the agent last tried.</summary>
    public DateTimeOffset? LastAttemptAt { get; init; }

    /// <summary>Set while the latest attempt failed: git's message, with credentials taken out, cut short.</summary>
    public string? LastError { get; init; }

    /// <summary>What kind of failure: one of <see cref="FetchProblems"/>. Null while fetching works.</summary>
    public string? Problem { get; init; }

    /// <summary>Failures in a row.</summary>
    public int Failures { get; init; }

    /// <summary>The earliest the agent fetches again.</summary>
    public DateTimeOffset? NextAttemptAt { get; init; }
}

/// <summary>The kinds of fetch failure <see cref="FetchHealth.Problem"/> names.</summary>
public static class FetchProblems
{
    public const string Authentication = "authentication";
    public const string RemoteGone = "remote-gone";
    public const string Offline = "offline";
    public const string TimedOut = "timed-out";
    public const string Refused = "refused";
    public const string Other = "other";
}

/// <summary>What git is in the middle of in one working tree (<see cref="GitState.InProgress"/>).</summary>
public sealed record GitOperationState
{
    public const string Merge = "merge";
    public const string Rebase = "rebase";
    public const string CherryPick = "cherry-pick";
    public const string Revert = "revert";
    public const string Am = "am";
    public const string Bisect = "bisect";

    /// <summary>One of the constants above, or null when only a lock is left.</summary>
    public string? Operation { get; init; }

    /// <summary>When <c>index.lock</c> was last written, when there is one. Git commands that write the index fail while it is there.</summary>
    public DateTimeOffset? IndexLockSince { get; init; }

    [JsonIgnore]
    public bool HasOperation => Operation is not null;

    /// <summary>"merge", "rebase", "cherry-pick", "revert", "git am", "bisect": for "a merge is in progress".</summary>
    public string Describe() => Operation switch
    {
        Am => "git am",
        null => "git operation",
        { } other => other,
    };
}

public sealed record CommitInfo
{
    public required string Sha { get; init; }
    public DateTimeOffset Date { get; init; }
    public string Subject { get; init; } = "";
    public string Author { get; init; } = "";
}

/// <summary>One changed path of a working tree and when it was last written. The name only.</summary>
public sealed record RecentChange
{
    /// <summary>How many paths an agent sends per working tree.</summary>
    public const int MaxPerRepo = 5;

    /// <summary>Relative to the working tree, with <c>/</c> separators, as <c>git status</c> prints it.</summary>
    public required string Path { get; init; }
    public DateTimeOffset ModifiedAt { get; init; }

    /// <summary>True for an untracked path; null for a tracked file with changes.</summary>
    public bool? Untracked { get; init; }
}

public sealed record RemoteInfo
{
    public required string Name { get; init; }

    /// <summary>Fetch URL with any embedded credentials removed.</summary>
    public required string Url { get; init; }

    /// <summary>Lower-cased <c>host/owner/repo</c>, or null when the URL is not a hosted remote.</summary>
    public string? Normalized { get; init; }
}

public sealed record BranchInfo
{
    public required string Name { get; init; }
    public string Sha { get; init; } = "";
    public string? Upstream { get; init; }
    public bool UpstreamGone { get; init; }
    public int Ahead { get; init; }
    public int Behind { get; init; }
    public bool IsCurrent { get; init; }

    /// <summary>Null when the default branch could not be determined.</summary>
    public bool? MergedIntoDefault { get; init; }

    /// <summary>
    /// Whether the branch is merged into the line the branch map is drawn along
    /// (<see cref="CommitGraph.TrunkRef"/>), when that is not the default branch: <c>develop</c> in a
    /// git-flow repository. Null when the two are the same line, or the agent does not report it
    /// (before 0.6.0): <see cref="MergedIntoDefault"/> then answers for the map too. Only the map
    /// reads this; cleanup keeps meaning "merged into the default branch".
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MergedIntoTrunk { get; init; }
    public DateTimeOffset? LastCommitDate { get; init; }
    public string? Subject { get; init; }

    /// <summary>
    /// True when the branch's tip is reachable from some remote-tracking ref of any remote, as last
    /// fetched: nothing on it exists only here. That covers a branch that was merged and then deleted
    /// on the remote. Null when it was not worked out (agents before 0.6.0).
    /// </summary>
    public bool? OnRemote { get; init; }

    /// <summary>How many of the branch's commits are on no remote-tracking ref. Null when not counted (no remote, or too many to walk).</summary>
    public int? UnpushedCount { get; init; }

    /// <summary>The commit date of the oldest of those commits. Null when there are none or they were not counted.</summary>
    public DateTimeOffset? OldestUnpushedAt { get; init; }

    /// <summary>
    /// For a branch with commits on no remote that is not merged: the commit of the trunk that already
    /// carries its change, when the agent proved it (a squash merge whose diff matches the branch's, or
    /// every commit cherry-picked/rebased onto the trunk with the same patch). Its unpushed commits then
    /// lose nothing if deleted. Null when not proven, or from agents that do not check.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SquashMergedInto { get; init; }
}

/// <summary>A remote-tracking branch, as last fetched.</summary>
public sealed record RemoteBranchInfo
{
    /// <summary>Most remote branches sent for one repository.</summary>
    public const int MaxCount = 200;

    /// <summary>Short name, e.g. <c>origin/feature-x</c>.</summary>
    public required string Name { get; init; }

    /// <summary>The remote it belongs to (<c>origin</c>), when it is one of the repository's remotes.</summary>
    public string? Remote { get; init; }
    public required string Sha { get; init; }

    /// <summary>The committer date of the commit it points at.</summary>
    public DateTimeOffset? Date { get; init; }
}

public sealed record WorktreeInfo
{
    public required string Path { get; init; }
    public string? Head { get; init; }
    public string? Branch { get; init; }
    public bool Detached { get; init; }
    public bool Bare { get; init; }
    public bool Locked { get; init; }
    public bool Prunable { get; init; }
    public string? PrunableReason { get; init; }

    /// <summary>
    /// True when the worktree is one T3 Code made for a thread (it lives under T3 Code's own folder,
    /// <c>~/.t3/worktrees</c>). T3 removes it when the thread is archived, so the dashboard does not offer to.
    /// Null for any other worktree, and from agents before 0.7.0.
    /// </summary>
    public bool? T3Owned { get; init; }
}

public sealed record StashInfo
{
    public int Index { get; init; }

    /// <summary>The stash commit. Identifies the stash even when indexes shift. Null from older agents.</summary>
    public string? Sha { get; init; }
    public DateTimeOffset Date { get; init; }
    public string Message { get; init; } = "";
    public string? Branch { get; init; }

    /// <summary>The commit the stash was made on. Null from older agents.</summary>
    public string? BaseSha { get; init; }
}

/// <summary>
/// The extra facts behind the "only copy" and "safe to remove" analysis. Names and counts only: the
/// agent never reads or sends the contents of a file. Every list is capped at <see cref="MaxNames"/>;
/// the matching count is the real total.
/// </summary>
public sealed record SafetyFacts
{
    /// <summary>Most names sent in any one list.</summary>
    public const int MaxNames = 50;

    /// <summary>How many tags the repository has.</summary>
    public int TagCount { get; init; }

    /// <summary>Tags that are on no remote (or point at something else there). Without a remote, every tag.</summary>
    public IReadOnlyList<string> LocalOnlyTags { get; init; } = [];
    public int LocalOnlyTagCount { get; init; }

    /// <summary>
    /// When the agent last listed the remotes' tags to compare. Null when it never has (fetching is off
    /// on that machine, or the remote could not be reached): with a remote and <see cref="TagCount"/>
    /// above zero, the local-only tags are then unknown, not none.
    /// </summary>
    public DateTimeOffset? RemoteTagsCheckedAt { get; init; }

    /// <summary>
    /// True when <see cref="BranchInfo.OnRemote"/> was worked out for every branch. False when the
    /// repository has a remote but the check failed.
    /// </summary>
    public bool BranchesChecked { get; init; }

    /// <summary>
    /// Whether the checked-out commit is on some remote-tracking ref. Matters for a detached HEAD, whose
    /// commits no branch holds. Null when unknown or there is no commit yet.
    /// </summary>
    public bool? HeadOnRemote { get; init; }

    /// <summary>
    /// Ignored files and folders that are not known build output or caches, relative to the working
    /// tree: local config, databases, notes. A folder ends with <c>/</c>. Deleting the clone loses them.
    /// </summary>
    public IReadOnlyList<string> IgnoredFiles { get; init; } = [];
    public int IgnoredFileCount { get; init; }

    /// <summary>
    /// Untracked files with a name that looks like a secret (<c>.env</c>, <c>*.pem</c>, <c>id_rsa</c>…)
    /// that <c>.gitignore</c> does not cover, relative to the working tree. Names only.
    /// </summary>
    public IReadOnlyList<string> SecretFiles { get; init; } = [];
    public int SecretFileCount { get; init; }

    /// <summary>Every submodule of the working tree, nested ones included.</summary>
    public IReadOnlyList<SubmoduleInfo> Submodules { get; init; } = [];

    /// <summary>
    /// Whether the agent listed the tracked files git is told not to look at (<c>git update-index
    /// --skip-worktree</c> or <c>--assume-unchanged</c>): an edit to one does not show in <c>git status</c>.
    /// False when the listing failed. Null from agents before 0.8.4, which did not look.
    /// </summary>
    public bool? UnwatchedFilesChecked { get; init; }

    /// <summary>
    /// Those files, relative to the working tree, that are present in it (a sparse checkout marks the
    /// files it leaves out the same way; those are not there and hold nothing). Null from older agents.
    /// </summary>
    public IReadOnlyList<string>? UnwatchedFiles { get; init; }
    public int? UnwatchedFileCount { get; init; }

    /// <summary>
    /// Paths the index records as a nested repository (a gitlink, mode 160000) that no <c>.gitmodules</c>
    /// entry explains, so the submodule checks never look inside them. Null from agents before 0.8.4.
    /// </summary>
    public IReadOnlyList<string>? UnregisteredGitlinks { get; init; }
}

/// <summary>One submodule, as seen from the working tree that contains it.</summary>
public sealed record SubmoduleInfo
{
    /// <summary>Path relative to the containing working tree.</summary>
    public required string Path { get; init; }

    /// <summary>False when the submodule is registered but not checked out here: there is nothing local to lose.</summary>
    public bool Initialized { get; init; }

    /// <summary>False when the agent did not look inside (too many submodules, or git failed): its state is unknown.</summary>
    public bool Checked { get; init; }

    /// <summary>Uncommitted changes or untracked files inside the submodule.</summary>
    public bool Dirty { get; init; }

    /// <summary>The submodule has commits, on its HEAD or a local branch, that are on none of its remotes.</summary>
    public bool Unpushed { get; init; }

    /// <summary>Stashes kept in the submodule's own repository.</summary>
    public int Stashes { get; init; }
}

/// <summary>
/// Part of a repository's commit graph, small enough to send with every snapshot. Commits are
/// content-addressed, so the hub joins the graphs of several machines by <see cref="GraphCommit.Sha"/>.
/// </summary>
public sealed record CommitGraph
{
    /// <summary>The ref the default branch was read from: <c>origin/main</c>, or the local branch when there is no remote one.</summary>
    public string? TrunkRef { get; init; }

    public IReadOnlyList<GraphCommit> Commits { get; init; } = [];

    /// <summary>Remote-tracking tips that matter: the upstream of each local branch and the default branch's remote ref.</summary>
    public IReadOnlyList<GraphRef> RemoteRefs { get; init; } = [];

    /// <summary>True when there were more commits off the default branch than the agent sends.</summary>
    public bool Truncated { get; init; }

    /// <summary>How many commits are off the default branch in all, when <see cref="Truncated"/> and it could be counted.</summary>
    public int? SideCommitCount { get; init; }
}

public sealed record GraphCommit
{
    public required string Sha { get; init; }

    /// <summary>All parents, whether or not they are in <see cref="CommitGraph.Commits"/>.</summary>
    public IReadOnlyList<string> Parents { get; init; } = [];
    public DateTimeOffset Date { get; init; }
    public string Author { get; init; } = "";
    public string Subject { get; init; } = "";

    /// <summary>
    /// For a commit on the default branch's first-parent line: how many commits that line has up to and
    /// including this one. The same on every machine, so the hub can order these commits and say how
    /// many lie between two of them.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TrunkPos { get; init; }

    /// <summary>
    /// True for a commit that is part of the default branch's history but not on its first-parent line:
    /// the tip of a branch that was merged, for instance. Such a commit has no <see cref="TrunkPos"/>.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool InTrunk { get; init; }

    /// <summary>True when the commit is on a local branch and on no remote-tracking branch of any remote.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Unpushed { get; init; }

    /// <summary>
    /// For a commit that is in the default branch's history but not on its first-parent line (a merged
    /// branch's tip, or the commit a branch forks from inside one): the first commit of that line to
    /// contain it, which is the merge that brought it in. The agent also sends the commits that lead
    /// from here up to that merge when they are few; when they are not, this is the only link, and the
    /// hub draws it. Null when not worked out (agents before 0.6.0, or merged too long ago).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? JoinsTrunkAt { get; init; }

    /// <summary>
    /// With <see cref="JoinsTrunkAt"/>, when the commits between this one and that merge were too many
    /// to send: how many there are on the shortest way up (not counting either end). The hub draws them
    /// as one collapsed run. Null when they were sent, or not counted (agents before 0.7.x).
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? JoinDistance { get; init; }

    /// <summary>
    /// An <see cref="Unpushed"/> commit whose change is on the trunk already: it belongs to a branch the
    /// agent proved was squash-merged (<see cref="BranchInfo.SquashMergedInto"/>). Older hubs still see it as unpushed.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SquashMerged { get; init; }
}

/// <summary>A remote-tracking ref and the commit it points at, as this machine last fetched it.</summary>
public sealed record GraphRef
{
    /// <summary>Short name, e.g. <c>origin/feature-x</c>.</summary>
    public required string Name { get; init; }
    public required string Sha { get; init; }
}

public sealed record DescriptionInputs
{
    public string? ReadmeExcerpt { get; init; }
    public IReadOnlyList<ManifestInfo> Manifests { get; init; } = [];
}

public sealed record ManifestInfo
{
    /// <summary>File name relative to the repo, e.g. <c>package.json</c>.</summary>
    public required string File { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
}

public sealed record SizeInfo
{
    public long TotalBytes { get; init; }
    public long ReclaimableBytes { get; init; }
    public IReadOnlyList<ReclaimableDir> ReclaimableDirs { get; init; } = [];
    public DateTimeOffset MeasuredAt { get; init; }
}

public sealed record ReclaimableDir
{
    public required string Path { get; init; }
    public long Bytes { get; init; }
}

/// <summary>Shallow summary of a folder that is not a git repo.</summary>
public sealed record FolderSummary
{
    public int FileCount { get; init; }
    public int DirectoryCount { get; init; }
    public IReadOnlyList<string> SampleNames { get; init; } = [];
}

/// <summary>
/// <c>POST /api/v1/agents/hello</c>: an agent saying it is up, with its key, without a scan. A version that has
/// just updated itself confirms the update with it (hubs from 0.8.4; an older hub answers 404 and the agent
/// pushes a snapshot instead).
/// </summary>
public sealed record AgentHello
{
    public required string MachineId { get; init; }
    public string AgentVersion { get; init; } = "";
}

/// <summary>Response to a snapshot push.</summary>
public sealed record IngestResponse
{
    public required string MachineId { get; init; }
    public int Entries { get; init; }
    public DateTimeOffset ReceivedAt { get; init; }
}
