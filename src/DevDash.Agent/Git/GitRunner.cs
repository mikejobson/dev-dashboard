using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Extensions.Logging;

namespace DevDash.Agent.Git;

/// <param name="OutputAbandoned">Git exited, but something it started (a credential helper daemon, an ssh
/// connection kept open) still held its output, so reading it was given up: the output is not all there.</param>
public sealed record GitResult(int ExitCode, string StdOut, string StdErr, bool TimedOut, bool OutputAbandoned = false)
{
    public bool Ok => ExitCode == 0 && !TimedOut && !OutputAbandoned;
}

/// <summary>
/// The only place the agent starts git. Arguments go to the process as a list (never through a shell),
/// credential prompts are disabled, and every call has a timeout. Scanning can only run an allowlist of
/// read-only commands plus <c>fetch --prune --quiet</c> and <c>ls-remote --tags</c>, which reads the
/// remote and changes nothing locally. The separate, opt-in agent actions
/// (<c>Actions/ActionExecutor</c>) run their own fixed commands through <see cref="ExecuteAsync"/>.
/// </summary>
public sealed class GitRunner
{
    private static readonly string[] FetchArgs = ["fetch", "--prune", "--quiet"];

    /// <summary>
    /// Keeps read-only commands free of side effects: no index refresh. (No fsmonitor daemon either,
    /// which every command gets from <see cref="Hardening"/>: a repo with <c>core.fsmonitor=true</c> would
    /// otherwise have <c>git status</c> start a background daemon and create a socket inside <c>.git</c>.)
    /// </summary>
    private static readonly string[] ReadOnlyPrefix = ["--no-optional-locks"];

    /// <summary>
    /// Put in front of every git the agent starts. A repository whose <c>.git</c> arrived some way other
    /// than a clone (unpacked from an archive, synced, copied from someone else) brings its own config and
    /// hooks, and the agent runs git in it on its own, without anyone asking. Command-line config wins over
    /// the repository's, so: no hooks (a hooks "folder" that cannot hold any), no fsmonitor daemon, no
    /// signature checks (which run <c>gpg.program</c>), no <c>ext::</c> transport (which runs any command as
    /// a "remote"), and the file transport only for the user's own URLs, not ones a submodule asks for.
    /// The hooks path must stay first: <see cref="ExecuteAsync"/> drops it for a push the user asked for.
    /// </summary>
    private static readonly string[] Hardening =
    [
        "-c", "core.hooksPath=" + (OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
        "-c", "core.fsmonitor=false",
        "-c", "log.showSignature=false",
        "-c", "protocol.ext.allow=never",
        "-c", "protocol.file.allow=user",
    ];

    private readonly string _gitPath;
    private readonly ILogger? _logger;

    /// <summary>The keys each config file sets, by file, with its last write and length: read again only when it changes.</summary>
    private readonly ConcurrentDictionary<string, (DateTime Written, long Length, IReadOnlyList<string> Keys)> _configKeys = new(StringComparer.Ordinal);

    public GitRunner(string gitPath = "git", ILogger? logger = null)
    {
        _gitPath = gitPath;
        _logger = logger;
    }

    /// <summary>
    /// How long to keep reading a command's output after it has exited. A program it started that lives on
    /// (a credential helper daemon, an ssh <c>ControlPersist</c> master) may hold the pipe open for minutes.
    /// </summary>
    internal TimeSpan DrainTimeout { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How long a command that writes (<c>write: true</c>) may go on finishing when the agent is asked to stop.
    /// Under the 20 seconds launchd waits before it kills a job, and the host's 30-second shutdown timeout.
    /// </summary>
    internal TimeSpan StopGrace { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>On macOS and Linux, how long a write that must be stopped has after <c>SIGTERM</c> (git then removes its lock files) before it is killed.</summary>
    internal TimeSpan TerminateGrace { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>Runs a read-only git command in <paramref name="workingDirectory"/>.</summary>
    public Task<GitResult> RunAsync(string workingDirectory, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct = default)
    {
        EnsureReadOnly(args);
        return ExecuteAsync(workingDirectory, [.. ReadOnlyPrefix, .. args], timeout, ct);
    }

    /// <summary>
    /// Runs <c>git fetch --prune --quiet</c>: the agent's only write, and it only touches remote-tracking refs.
    /// Automatic gc/maintenance is switched off so nothing else in the repository changes.
    /// </summary>
    public Task<GitResult> FetchAsync(string workingDirectory, TimeSpan timeout, CancellationToken ct = default) =>
        ExecuteAsync(workingDirectory, ["-c", "gc.auto=0", "-c", "maintenance.auto=false", .. FetchArgs], timeout, ct);

    /// <summary>
    /// Runs <c>git ls-remote --tags --refs -- &lt;remote&gt;</c>: lists the tags a remote has, to tell which
    /// local tags exist nowhere else. It talks to the remote, like a fetch, and writes nothing.
    /// </summary>
    public Task<GitResult> ListRemoteTagsAsync(string workingDirectory, string remote, TimeSpan timeout, CancellationToken ct = default) =>
        ExecuteAsync(workingDirectory, ["ls-remote", "--tags", "--refs", "--", remote], timeout, ct);

    /// <summary>Throws unless <paramref name="args"/> is one of the read-only commands the scanner uses.</summary>
    public static void EnsureReadOnly(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            throw new ArgumentException("No git command given.", nameof(args));
        }

        var ok = args[0] switch
        {
            "status" => args.Skip(1).All(a => a.StartsWith("--", StringComparison.Ordinal)),
            "for-each-ref" => true,
            "rev-parse" => true,
            "log" => true,
            "rev-list" => args.Count >= 3 && args[1] == "--count", // counts commits, prints one number
            "merge-base" => args.Count == 3 && args.Skip(1).All(IsObjectName), // prints one commit
            "diff" => IsCommitDiff(args), // compares two commits; no working tree, no --output
            "symbolic-ref" => args.Count == 3 && args[1] == "--short", // read form only
            "remote" => args.Count == 2 && args[1] == "-v",
            "worktree" => args.Count >= 2 && args[1] == "list",
            "stash" => args.Count >= 2 && args[1] == "list",
            "check-ignore" => args is [_, "-q", "--", _], // exit code only: is this one path ignored
            "ls-files" => (args.Count == 3 && args[1] == "--") // lists what git tracks under one path
                || args is [_, "-v", "-s", "-z"], // the index's flags and modes: skip-worktree, assume-unchanged, gitlinks
            "config" => args.Count == 3 && args[1] == "--get" && args[2] == "user.email", // reads one value; compared locally, never sent
            "submodule" => args.Count == 3 && args[1] == "status" && args[2] == "--recursive", // lists them, nothing else
            _ => false,
        };

        if (!ok)
        {
            throw new InvalidOperationException($"git {string.Join(' ', args)} is not on the agent's read-only allowlist.");
        }
    }

    /// <summary>Flags a commit-to-commit <c>git diff</c> may take: output shape only, nothing that runs a helper or writes a file.</summary>
    private static readonly HashSet<string> DiffFlags = new(StringComparer.Ordinal)
    {
        "--no-ext-diff", "--no-textconv", "--no-color", "--no-renames", "--name-only", "--unified=0", "--full-index",
    };

    /// <summary><c>git diff [allowed flags] &lt;sha&gt; &lt;sha&gt;</c>: exactly two full commit names, so it never reads the working tree.</summary>
    private static bool IsCommitDiff(IReadOnlyList<string> args) =>
        args.Skip(1).Count(IsObjectName) == 2
        && args.Skip(1).All(a => IsObjectName(a) || DiffFlags.Contains(a))
        && args.Contains("--no-ext-diff") && args.Contains("--no-textconv");

    private static bool IsObjectName(string arg) =>
        arg.Length is 40 or 64 && arg.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    /// <summary>
    /// Starts git with these arguments, behind <see cref="Hardening"/>, unless the repository's own config
    /// could make this command run a program (<see cref="RefusalAsync"/>): then nothing is started, and the
    /// result is a failure that says why. Internal so that the scanner cannot reach it: besides this class,
    /// only <c>Actions/</c> calls it, with the fixed argument lists of allowlisted agent actions.
    /// </summary>
    /// <param name="runHooks">Leave the repository's hooks on: only for a push the user asked for, whose
    /// <c>pre-push</c> hook (Git LFS uploading its objects, say) has to run for the push to be right.</param>
    /// <param name="write">The command changes the repository or its working tree. Git is then not cut off
    /// part-way when the agent is asked to stop: it gets <see cref="StopGrace"/> to finish first. If it still has
    /// to be stopped (that, or its timeout), it is asked to stop (<c>SIGTERM</c>, so git removes its lock files)
    /// before it is killed, and a lock file left behind is named in the result.</param>
    internal async Task<GitResult> ExecuteAsync(string workingDirectory, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, bool runHooks = false, bool write = false)
    {
        // Timing hook for the scan's cost summary (§29): a no-op outside a scan. Includes the config check below.
        using var cost = Scanning.ScanCost.Start(Scanning.ScanCost.GitName(args));
        if (await RefusalAsync(workingDirectory, Command(args), timeout, ct).ConfigureAwait(false) is { } refusal)
        {
            return new GitResult(-1, "", refusal, false);
        }

        var result = await StartAsync(workingDirectory, [.. runHooks ? Hardening[2..] : Hardening, .. args], timeout, ct, write).ConfigureAwait(false);
        cost?.Finish(result.TimedOut);
        return result;
    }

    /// <summary>The git command in an argument list: the first argument that is not a global option (or a <c>-c</c> value).</summary>
    internal static string? Command(IReadOnlyList<string> args)
    {
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "-c")
            {
                i++;
            }
            else if (!args[i].StartsWith('-'))
            {
                return args[i];
            }
        }

        return null;
    }

    /// <summary>Commands that talk to a remote: the transport, credential helpers and ssh are all in play.</summary>
    private static bool IsNetwork(string? command) => command is "fetch" or "pull" or "push" or "ls-remote";

    /// <summary>
    /// Why this command must not run in this repository, or null when it may. Only the repository's own
    /// (local and per-worktree) config is looked at, never the user's global config, and includes are not
    /// followed but refused:
    /// <list type="bullet">
    /// <item>Before a network command: any include, <c>core.sshCommand</c>, <c>core.gitProxy</c>,
    /// <c>core.askPass</c>, <c>core.alternateRefsCommand</c>, any <c>*.program</c>, a credential helper,
    /// <c>*.uploadpack</c>/<c>*.receivepack</c>, <c>remote.*.vcs</c> (a remote helper) or a
    /// <c>protocol.*.allow</c>.</item>
    /// <item>Before <c>status</c>, which runs clean filters on files it reads again and looks into
    /// submodules: any include, a <c>filter.*.clean/smudge/process</c> or a <c>diff.*.textconv/command</c>,
    /// in the repository's config or any submodule's. (<c>core.fsmonitor</c> and <c>core.hooksPath</c> are
    /// overridden by <see cref="Hardening"/>, so a repository may set them; husky sets the hooks path.)</item>
    /// </list>
    /// </summary>
    internal async Task<string?> RefusalAsync(string workingDirectory, string? command, TimeSpan timeout, CancellationToken ct)
    {
        var network = IsNetwork(command);
        if (!network && command != "status")
        {
            return null;
        }

        var dirs = await StartAsync(workingDirectory, [.. Hardening, "rev-parse", "--path-format=absolute", "--git-common-dir", "--git-dir"], timeout, ct).ConfigureAwait(false);
        var lines = dirs.StdOut.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (!dirs.Ok || lines.Length == 0)
        {
            return null; // not a repository: the command itself will say so
        }

        var commonDir = lines[0];
        var gitDir = lines.Length > 1 ? lines[1] : commonDir;
        List<string> files = [Path.Combine(commonDir, "config"), Path.Combine(commonDir, "config.worktree"), Path.Combine(gitDir, "config.worktree")];
        if (!network)
        {
            files.AddRange(SubmoduleConfigs(Path.Combine(commonDir, "modules")));
        }

        foreach (var file in files.Distinct(StringComparer.Ordinal))
        {
            foreach (var key in await ConfigKeysAsync(workingDirectory, file, timeout, ct).ConfigureAwait(false))
            {
                if (network ? RunsProgramOnNetwork(key) : RunsProgramOnStatus(key))
                {
                    return $"git {command} was not run: this repository's own config ({file}) sets {key}, which could run a program.";
                }
            }
        }

        return null;
    }

    internal static bool RunsProgramOnNetwork(string key)
    {
        var (section, name) = Split(key);
        return section is "include" or "includeif"
            || key.ToLowerInvariant() is "core.sshcommand" or "core.gitproxy" or "core.askpass" or "core.alternaterefscommand"
            || name is "program" or "uploadpack" or "receivepack"
            || (section == "credential" && name == "helper")
            || (section == "remote" && name == "vcs")
            || (section == "protocol" && name == "allow");
    }

    internal static bool RunsProgramOnStatus(string key)
    {
        var (section, name) = Split(key);
        return section is "include" or "includeif"
            || (section == "filter" && name is "clean" or "smudge" or "process")
            || (section == "diff" && name is "textconv" or "command");
    }

    /// <summary>
    /// <c>git lfs install --local</c> writes these exact filter commands into a repository's own config. They
    /// run the git-lfs found on PATH, not anything the repository chose, so they are no reason to refuse.
    /// </summary>
    internal static bool IsStandardLfs(string key, string value) =>
        key.Trim().ToLowerInvariant() switch
        {
            "filter.lfs.clean" => value.Trim() == "git-lfs clean -- %f",
            "filter.lfs.smudge" => value.Trim() is "git-lfs smudge -- %f" or "git-lfs smudge --skip -- %f",
            "filter.lfs.process" => value.Trim() is "git-lfs filter-process" or "git-lfs filter-process --skip",
            _ => false,
        };

    /// <summary>A config key's section and variable name, lower-cased (the subsection between them is not needed).</summary>
    private static (string Section, string Name) Split(string key)
    {
        var lower = key.ToLowerInvariant();
        var first = lower.IndexOf('.');
        return first < 0 ? (lower, "") : (lower[..first], lower[(lower.LastIndexOf('.') + 1)..]);
    }

    /// <summary>The config files of a repository's submodules (and theirs), a bounded number.</summary>
    private static List<string> SubmoduleConfigs(string modules)
    {
        try
        {
            return Directory.Exists(modules)
                ? Directory.EnumerateFiles(modules, "config", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 6, IgnoreInaccessible = true }).Take(100).ToList()
                : [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }

    /// <summary>The keys one config file sets, as git reads it, includes not followed. None when the file is missing.</summary>
    private async Task<IReadOnlyList<string>> ConfigKeysAsync(string workingDirectory, string file, TimeSpan timeout, CancellationToken ct)
    {
        FileInfo info;
        try
        {
            info = new FileInfo(file);
            if (!info.Exists)
            {
                return [];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return [];
        }

        if (_configKeys.TryGetValue(file, out var known) && known.Written == info.LastWriteTimeUtc && known.Length == info.Length)
        {
            return known.Keys;
        }

        var listed = await StartAsync(workingDirectory, [.. Hardening, "config", "--file", file, "--no-includes", "--list", "-z"], timeout, ct).ConfigureAwait(false);

        // A config file git cannot read fails the command too; still, no answer is not taken as "nothing set".
        IReadOnlyList<string> keys = listed.Ok
            ? listed.StdOut.Split('\0', StringSplitOptions.RemoveEmptyEntries)
                .Select(entry => entry.Split('\n', 2))
                .Where(pair => !IsStandardLfs(pair[0], pair.Length > 1 ? pair[1] : ""))
                .Select(pair => pair[0].Trim())
                .ToList()
            : ["include.unreadable"];
        if (listed.Ok)
        {
            _configKeys[file] = (info.LastWriteTimeUtc, info.Length, keys);
        }

        return keys;
    }

    /// <summary>Starts git with exactly these arguments.</summary>
    private async Task<GitResult> StartAsync(string workingDirectory, IReadOnlyList<string> args, TimeSpan timeout, CancellationToken ct, bool write = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = _gitPath,
            WorkingDirectory = workingDirectory,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };
        foreach (var arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        // Never wait for a human: no terminal prompts, no credential-manager UI, no askpass dialogs.
        psi.Environment["GIT_TERMINAL_PROMPT"] = "0";
        psi.Environment["GCM_INTERACTIVE"] = "never";
        psi.Environment["GIT_ASKPASS"] = "";
        psi.Environment["SSH_ASKPASS"] = "";
        // Do not refresh the index or take locks for read-only commands.
        psi.Environment["GIT_OPTIONAL_LOCKS"] = "0";
        // Stable, parseable output.
        psi.Environment["LC_ALL"] = "C";
        psi.Environment["GIT_PAGER"] = "cat";

        using var process = new Process { StartInfo = psi };
        try
        {
            process.Start();
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return new GitResult(-1, "", $"Could not start git: {ex.Message}", false);
        }

        process.StandardInput.Close();
        using var drain = new CancellationTokenSource();
        var stdout = process.StandardOutput.ReadToEndAsync(drain.Token);
        var stderr = process.StandardError.ReadToEndAsync(drain.Token);

        // A read is stopped at once when the agent stops. A write is given StopGrace to finish on its own first:
        // killed part-way, git can leave a half-updated working tree, a half-removed worktree or a stale index.lock.
        using var deadline = new CancellationTokenSource(timeout);
        using var grace = new CancellationTokenSource();
        using var stopping = write ? ct.Register(() => CancelAfter(grace, StopGrace)) : default;
        using var wait = write
            ? CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, grace.Token)
            : CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, ct);
        try
        {
            await process.WaitForExitAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            await StopAsync(process, gently: write).ConfigureAwait(false);
            Abandon(drain, stdout, stderr);
            var why = ct.IsCancellationRequested ? "the agent is stopping" : $"it timed out after {timeout.TotalSeconds:0}s";
            var left = write ? LeftoverLock(workingDirectory) : null;
            if (write)
            {
                _logger?.LogWarning("Stopped git {Command} in {Directory} part-way because {Why}{Lock}", Command(args), workingDirectory, why,
                    left is null ? "" : $"; it left {left} behind");
            }

            ct.ThrowIfCancellationRequested();
            var note = left is null ? "" : $" It was stopped part-way and left {left} behind: check the working tree with git status, and once no git is running there, delete that file.";
            return new GitResult(-1, "", $"git {args[^1]} timed out after {timeout.TotalSeconds:0}s.{note}", true);
        }

        // Git has exited, but a program it started may still hold the pipes open: read for a little longer, then give up.
        var exit = process.ExitCode;
        var both = Task.WhenAll(stdout, stderr);
        if (await Task.WhenAny(both, Task.Delay(DrainTimeout, CancellationToken.None)).ConfigureAwait(false) != both)
        {
            Abandon(drain, stdout, stderr);
            _logger?.LogWarning("git {Command} in {Directory} exited with code {Exit}, but a program it started still holds its output open; stopped reading after {Seconds}s",
                Command(args), workingDirectory, exit, DrainTimeout.TotalSeconds);
            return new GitResult(exit, "", $"git {Command(args)} exited with code {exit}, but a program it started (a credential helper, or an ssh connection kept open) still holds its output, so its output was given up after {DrainTimeout.TotalSeconds:0}s.", false, OutputAbandoned: true);
        }

        return new GitResult(exit, await stdout.ConfigureAwait(false), await stderr.ConfigureAwait(false), false);
    }

    private static void CancelAfter(CancellationTokenSource source, TimeSpan delay)
    {
        try
        {
            source.CancelAfter(delay);
        }
        catch (ObjectDisposedException)
        {
            // the command has already finished
        }
    }

    /// <summary>Stops reading output nobody will wait for, and keeps its failure from going unobserved.</summary>
    private static void Abandon(CancellationTokenSource drain, params Task[] readers)
    {
        drain.Cancel();
        foreach (var reader in readers)
        {
            _ = reader.ContinueWith(static t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
        }
    }

    /// <summary>
    /// Stops git and everything it started. <paramref name="gently"/>, on macOS and Linux, it is first sent
    /// <c>SIGTERM</c>, on which git removes its own lock files, and only killed if it has not ended after
    /// <see cref="TerminateGrace"/>. Windows has no such signal: there it is killed.
    /// </summary>
    private async Task StopAsync(Process process, bool gently)
    {
        if (gently && !OperatingSystem.IsWindows())
        {
            try
            {
                if (!process.HasExited && Terminate(process.Id) == 0)
                {
                    using var patience = new CancellationTokenSource(TerminateGrace);
                    await process.WaitForExitAsync(patience.Token).ConfigureAwait(false);
                    return;
                }
            }
            catch (OperationCanceledException)
            {
                // still running: killed below
            }
            catch (Exception ex) when (ex is InvalidOperationException or DllNotFoundException or EntryPointNotFoundException)
            {
                // gone already, or no kill(2) to call: killed below
            }
        }

        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already exited
        }
    }

    /// <summary>
    /// The <c>index.lock</c> of the working tree at <paramref name="workingDirectory"/>, when one is there after
    /// git was stopped. Found from the <c>.git</c> folder or file directly: no git is run to find it.
    /// </summary>
    internal static string? LeftoverLock(string workingDirectory)
    {
        try
        {
            var dotGit = Path.Combine(workingDirectory, ".git");
            string? gitDir = null;
            if (Directory.Exists(dotGit))
            {
                gitDir = dotGit;
            }
            else if (File.Exists(dotGit) && File.ReadLines(dotGit).FirstOrDefault() is { } line && line.StartsWith("gitdir:", StringComparison.Ordinal))
            {
                var target = line["gitdir:".Length..].Trim();
                gitDir = Path.IsPathRooted(target) ? target : Path.GetFullPath(Path.Combine(workingDirectory, target));
            }

            var lockFile = gitDir is null ? null : Path.Combine(gitDir, "index.lock");
            return lockFile is not null && File.Exists(lockFile) ? lockFile : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return null;
        }
    }

    private const int SigTerm = 15;

#pragma warning disable CA2101, SYSLIB1054 // no strings to marshal; LibraryImport would need unsafe code switched on for the whole project
    [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
    private static extern int Kill(int pid, int signal);
#pragma warning restore CA2101, SYSLIB1054

    private static int Terminate(int pid) => Kill(pid, SigTerm);
}
