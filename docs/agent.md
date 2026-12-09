# The agent

`devdash-agent` runs on each machine whose code folders you want on the dashboard. It scans them with
git, pushes a snapshot to the hub every 15 minutes (and shortly after files change), and runs actions
from the dashboard only if you turn them on for that machine. The [README](../README.md#install-an-agent)
has the short version of installing it; this page has the details.

## Installing

The agent is one self-contained program, with no .NET install needed. It runs in the background as
you, not as root or SYSTEM, because it needs your code folders, your git config and your SSH keys
or credential helper. `git` must be on your `PATH`.

**macOS and Linux**

```sh
curl -fsSL https://raw.githubusercontent.com/mikejobson/dev-dashboard/main/scripts/install.sh \
  | sh -s -- --hub-url https://devdash.<your-tailnet>.ts.net --api-key <key>
```

**Windows** (PowerShell, no administrator rights)

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/mikejobson/dev-dashboard/main/scripts/install.ps1))) --hub-url https://devdash.<your-tailnet>.ts.net --api-key <key>
```

Add `--root <path>` (repeatable) to scan somewhere other than `~/Developer` (and `~/.t3/projects`,
when it exists), `--no-fetch` to stop the agent running `git fetch`, `--updates off|notify|auto` to
choose how the agent [updates itself](#updating-the-agent), any of the [options](#commands), or
`--set Key=Value` for any other `Agent` setting. `devdash-agent install --help` lists them all, and
`--dry-run` prints what would be written without changing anything. `install` warns about a scan root
that does not exist (the agent skips it until it does).

What the script does:

1. Downloads the build for your OS and CPU from the latest
   [release](https://github.com/mikejobson/dev-dashboard/releases) and checks its SHA-256 against
   the release's `checksums.txt`, and `checksums.txt` against the release's signature
   (`install.sh` needs `openssl` for that and says so if it is missing; `install.ps1` uses Windows'
   own crypto). Set `DEVDASH_VERSION=0.8.3` to install that version instead of the latest (`v0.8.3`
   works too).
2. Puts `devdash-agent` in `~/.local/bin` (Windows: `%LOCALAPPDATA%\DevDash\bin`, added to your
   user `PATH`). `~/.local/bin` is not on the `PATH` on macOS by default, nor on every Linux; the
   script then prints the line to add to your shell profile. Until you add it, run the agent as
   `~/.local/bin/devdash-agent`.
3. Runs `devdash-agent install` with your arguments, which saves the configuration and registers
   and starts the service.

| | macOS | Linux | Windows |
|---|---|---|---|
| Service | LaunchAgent `com.github.mikejobson.devdash-agent` in `~/Library/LaunchAgents` | `systemd --user` unit `devdash-agent.service` | Scheduled task "DevDash Agent (*you*)", at logon, restarts on failure |
| Logs | `~/Library/Logs/DevDash` | `~/.local/state/devdash/logs` | `%LOCALAPPDATA%\DevDash\logs` |
| Config | `~/.config/devdash/agent.json` | same | `%USERPROFILE%\.config\devdash\agent.json` |

The API key is stored beside the config in `agent.key`, readable only by you (mode `0600`; on
Windows, an ACL with a single entry for your account). Logs roll daily and the last 14 files are
kept. Edit `agent.json` and run `devdash-agent restart` to change a setting by hand.

```sh
devdash-agent status             # configuration, hub reachability, service state
devdash-agent logs               # where the logs are, and the latest lines
devdash-agent restart            # also: start, stop
devdash-agent uninstall          # remove the service; keeps config and logs
devdash-agent uninstall --purge  # also delete the config, API key and logs
```

**Upgrade:** `devdash-agent update`, or the Update button on the Machines page: see
[Updating the agent](#updating-the-agent). Running the install one-liner again with no arguments
after `--` also works: it replaces the program, keeps your configuration and restarts the service.

**Remove completely:** `devdash-agent uninstall --purge`, then delete the program from the folder
in step 2.

Notes:

- **macOS Gatekeeper:** the binaries are not signed with an Apple Developer ID or notarised. A
  download made with `curl`, as the script does, is not quarantined and runs normally. If you
  download the archive in a browser instead, macOS will refuse to open it until you clear the flag:
  `xattr -d com.apple.quarantine ~/.local/bin/devdash-agent`.
- **Windows:** the task runs `devdash-agentw.exe`, the same program built without a console
  window. SmartScreen may warn about the unsigned download if you fetch the zip in a browser.
- **Linux:** the agent runs while you are logged in. To keep it running after you log out:
  `sudo loginctl enable-linger $USER`. A systemd user service does not inherit `SSH_AUTH_SOCK`, so
  SSH remotes that need an agent-held key will not fetch; HTTPS remotes with a credential helper
  are unaffected.

## Commands

`devdash-agent <command>` (from source: `dotnet run --project src/DevDash.Agent -- <command>`):

| Command | What it does |
|---|---|
| `scan --dry-run` | Prints the snapshot JSON. Never fetches, never pushes. |
| `scan` | Scans once and pushes to the hub. |
| `run` | Scans every 15 minutes, rescans an entry shortly after its files change, and pushes each time. |
| `status` | Shows the configuration, whether the hub is reachable, and the service state. |
| `install`, `uninstall`, `start`, `stop`, `restart`, `logs` | Run the agent as a background service: see [Installing](#installing). |
| `update`, `update --check`, `update --version 0.3.0` | Install the latest (or the named) release over this one, after verifying it: see [Updating the agent](#updating-the-agent). |
| `--version` | Prints the agent version. |

Options: `--root <path>` (repeatable), `--hub-url <url>`, `--api-key <key>`, `--api-key-file <file>`,
`--machine-id <id>` (default: the host name), `--no-fetch`, `--sizes`, `--no-watch`, `--no-deps`,
`--no-t3`, `--no-disk`, `--no-dev-servers`, `--enable-actions`, `--updates off|notify|auto`.
`devdash-agent --help` and `devdash-agent install --help` describe each.

Given to `run` or `scan`, an option applies to that run only. Given to `install`, it is saved in
`~/.config/devdash/agent.json` (under an `Agent` section) and the service is restarted, so that is how
to change an installed agent: for example `devdash-agent install --enable-actions`. Settings that have
no option of their own take `--set Key=Value` (`--set T3:AllowStartFromHub=true`). The same settings
can also come from `DEVDASH_Agent__*` environment variables.

## What the agent does to your repos

It reads them with `git status`, `for-each-ref`, `worktree list`, `stash list`, `remote -v`, `log`,
`rev-list --count`, `config --get user.email` and, in a repo that has submodules, `submodule status`. Its only write is `git fetch --prune --quiet`, at most every 4 hours per repo (and when
you click **Refresh** for that repo), which updates remote-tracking refs and nothing else. When it fetches it
also runs `git ls-remote --tags`, which lists the remote's tags and writes nothing. Turn both off with
`--no-fetch` or `"Agent": { "AutoFetch": { "Enabled": false } }`; a machine with it off never talks to a remote, Refresh included. Credential prompts are disabled and every git call
has a timeout. Once git (or a toolchain command) has exited, its output is read for 5 seconds more at
most: a program it started that lives on, such as a credential helper daemon or an ssh connection kept
open, cannot hold up the scan. The agent logs it when that happens. A fetch that fails (offline just after the machine wakes, a token that has expired, a
remote that has gone) is tried again 10 minutes later, then after 20, 40 and so on, never less often
than every 4 hours, and the Machines page says which repositories' fetches are failing and why (from
0.9.0; before, a failed fetch waited the full 4 hours, and its time was shown as the last fetch).

It never opens a file in your working trees apart from the README and manifests it describes a repo
from, and the small files that pin a tool version (`global.json`, `.nvmrc`, `.node-version`,
`package.json`, `.python-version`, `.tool-versions`: see [Toolchains](machines.md#toolchains)), of which only the
version is sent. Ignored files and secret-looking files (see [Safety](safety.md#safety)) are reported by name only.

About once a day per repo it also checks dependencies: for .NET it reads what restore already wrote
(`obj/project.assets.json`) and compares it with nuget.org's published data, and for npm it runs
`npm audit` and `npm outdated`; it keeps the counts. See [Dependency health](machines.md#dependency-health).
They only read; the agent never restores, installs or fixes anything. `--no-deps` turns that off.

Beyond your repos, and on by default, it also:

- **lists listening development servers** with every push: which processes listen on a TCP port
  (`lsof` and `ps` on macOS, `/proc` on Linux, PowerShell or `netstat` on Windows), kept only when
  they work inside a scanned repository or are a well-known dev tool. Coding agents and editors are
  never listed. `--no-dev-servers` turns it off. See [Dev servers](machines.md#dev-servers).
- **measures developer caches** outside your repos (NuGet, npm, pnpm, Yarn, Docker, Xcode, Homebrew,
  Gradle, Maven, .NET SDKs) about every 6 hours, by asking each tool where its cache is
  (`dotnet nuget locals all --list`, `npm config get cache`, `docker system df`…) and adding up
  folder sizes. Nothing is cleaned unless you click Clean with actions on. `--no-disk` turns it off.
  See [Disk](machines.md#disk).
- **reports installed toolchains** (`dotnet --list-sdks`, `node --version` and the like) every 6
  hours. See [Toolchains](machines.md#toolchains).

That is all it does unless you turn on agent actions for that machine (see
[Cleanup and agent actions](actions.md#running-a-fix-from-the-dashboard-agent-actions) and [Removing a project](safety.md#removing-a-project-and-cloning-it-back)).
They are off by default, and nothing the hub sends can turn them on.

Separately, an installed agent keeps one request open to the hub, waiting to hear that you have clicked
**Update** for it on the Machines page or **Refresh** for one of its folders. That is the default update
mode (`notify`); `--updates off` stops it (unless agent actions are on, which also need it). An update
never touches a repository: see [Updating the agent](#updating-the-agent).

## How long scans take

Each full scan reports what it cost (from 0.9.0): how long it took, the slowest entries, the commands
that took the most time across the scan (`git status`, `t3 thread list`, `tree walk`…), how many git
calls timed out, and the last time a full scan failed outright. The Machines page shows it under
**Agent health** (see [Agent health](machines.md#agent-health)), and `list_machines` gives Claude the
same. To see it on the command line, `devdash-agent scan --dry-run` prints it as `health` at the end of
the snapshot; with `DEVDASH_Logging__LogLevel__Default=Debug` it also logs every command's total.

What to expect:

- Most of a scan is `git status` in each working tree, and T3 Code's `thread list` for each repository
  that has a T3 project. A repository with many files, or one with many worktrees, costs the most.
- On macOS the agent installed by 0.9.0 or later runs at launchd's standard priority. Through 0.8.x it
  was installed as a `Background` job, which slowed it and every git it started about five times: scans
  that take 12 seconds in a terminal took minutes, and git timed out on a busy machine. An update does
  not rewrite the service definition, so run `devdash-agent install` once on each Mac that was
  installed before 0.9.0 (it keeps your saved settings). Agent health shows the scan time before and
  after.
- When git times out while four entries are scanned at once (`Agent:MaxParallelism`, 4), the entry is
  scanned once more on its own before it is shown stale; Agent health counts these.
- A repository T3 Code says is in no project is asked about again only once an hour
  (`Agent:T3:NoProjectRecheckMinutes`, 60); a refresh of that repository always asks.
- The first scan after the agent starts does more work than the ones after it: commit graphs, the
  heatmap and the squash-merge checks are worked out once and then kept until the branches move.

`Agent:GitTimeoutSeconds` (30) is the time limit for each git call.

## Updating the agent

An installed agent can replace itself with a newer release. There are three ways to start that, and
one code path behind all of them.

| | |
|---|---|
| **By hand** | `devdash-agent update` installs the latest release and restarts the service. `--check` only says whether there is one; `--version 0.3.0` installs that release (never an older one than is installed); `--no-restart` leaves the running service alone. |
| **From the dashboard** | The Machines page shows each agent's version against the latest release, with an **Update available** chip, an **Update** button per machine and **Update all**. You confirm in a dialog; the request then shows in the audit trail as queued, claimed, succeeded or failed, and the machine's version changes when the new agent reports. The Overview page says when any agent is behind. |
| **Automatically** | With `--updates auto`, the agent also looks for a new release itself about every 6 hours (plus a random part) and installs it, never while an action is running and only when the hub is reachable. |

**The update mode** is a setting on each machine, `Agent:Updates:Mode`, written by
`devdash-agent install --updates <mode>` (or `--set Updates:Mode=<mode>`, or by editing
`agent.json`). Nothing the hub sends can change it.

| Mode | The agent |
|---|---|
| `notify` (default) | updates when you ask from the dashboard or run `devdash-agent update`; never on its own |
| `auto` | as `notify`, and installs new releases itself |
| `off` | refuses updates from the dashboard and never updates on its own (`devdash-agent update` at the keyboard still works) |

This is independent of agent actions: `--enable-actions` is about git fixes in your repositories and
stays off by default; a machine with actions off still accepts an update in `notify` or `auto` mode,
and a machine with updates `off` refuses one even with actions on. The agent reports its mode, so the
dashboard only offers Update for machines that will accept it.

**What an update trusts.** The dashboard sends a version number and nothing else: no file, no URL.
The agent downloads that release from GitHub itself
(`https://github.com/mikejobson/dev-dashboard/releases/download/v<version>/`) and, before using any
of it:

1. checks that `checksums.txt` carries a valid signature (`checksums.txt.sig`, ECDSA P-256 over
   SHA-256) from the release key. The public key is compiled into the agent; there is no setting
   that changes it. An unsigned release, or one signed by anyone else, is refused;
2. checks `version.txt` and the archive for its platform against the SHA-256 values in that signed
   `checksums.txt`, and that the version is the one asked for and newer than the one installed;
3. unpacks the new program beside the current one and runs it once (`--version` must print the
   expected version) before anything is replaced.

`Agent:Updates:BaseUrl` points the agent at a mirror of the releases instead of GitHub (HTTPS only,
other than `localhost` for tests); the signature is checked whatever it points at.

**The swap.** The previous program is kept as `devdash-agent.old` beside the new one.

- **macOS and Linux:** the current file is copied to `.old`, then the new file is renamed over it.
  The rename is atomic, so the path always holds a complete program. The agent then exits and
  launchd (`KeepAlive`) or systemd (`Restart=always`) starts the new one, within about 30 seconds.
- **Windows:** a running `.exe` cannot be overwritten but can be renamed, so `devdash-agent.exe` and
  `devdash-agentw.exe` are both renamed to `.old` and the new pair moved in; the two always change
  together. The agent starts a small helper that waits for it to exit and runs the scheduled task
  again.

**Roll back.** After the swap the update is *pending*. The first snapshot the hub accepts from the
new version confirms it, and only then is `.old` deleted. If the new version starts 3 times without
getting that far (it keeps crashing), or runs for 5 minutes without it (it cannot reach or satisfy
the hub), it puts `.old` back, restarts into it, and the restored agent reports
"rolled back from X to Y" on the Machines page. Auto mode then leaves that version alone for a day.
`devdash-agent status` shows a pending update and how the last one ended. The record is
`devdash-agent.update.json`, beside the program. If an update ever leaves an agent that will not
start at all, put the previous one back by hand: rename `devdash-agent.old` to `devdash-agent` and
run `devdash-agent restart`.

**The hub's side.** The hub asks GitHub for the latest release once an hour (the Machines page has
*Check now*). The repository is public, so this works with no token; `GITHUB_TOKEN` only raises the
rate limit. Drafts and pre-releases are ignored. Settings, under `Hub:Updates` (or
`Hub__Updates__*` in the environment): `Enabled` (default `true`; `false` turns off both the check
and the Update buttons), `Repository` (default `mikejobson/dev-dashboard`), `CheckIntervalMinutes`
(60), `IncludePrereleases` (`false`).
