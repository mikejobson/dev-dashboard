# Machines: toolchains, dependencies, disk and dev servers

## Toolchains

The Machines page has a **Toolchains** section: what each machine has installed, and which repos on
it pin a version it does not have. The same thing is a Cleanup finding ("Pinned tool version not
installed"), and a repo's page lists each pin with **installed** or **missing** per machine.

**What is installed.** When it starts, and every 6 hours after, the agent runs `dotnet --list-sdks`,
`node --version`, `python3 --version`, `go version`, `rustc --version` and `java -version`. Each is
started directly (no shell) with a 10 second limit. A background service starts with a bare `PATH`,
so the agent also looks where installers put things: Homebrew, `~/.dotnet`,
`/usr/local/share/dotnet`, `~/.cargo/bin`, `%ProgramFiles%` and so on. Versions held by nvm, fnm,
volta, pyenv, asdf and mise are read off their folder names without starting anything. On macOS the
`/usr/bin/python3` and `/usr/bin/java` stand-ins are only run when the real thing is installed, since
otherwise they open an install dialog.

**What a repo pins.** From the top of each working tree:

| File | Read |
|---|---|
| `global.json` | `sdk.version`, `sdk.rollForward`, `sdk.allowPrerelease` |
| `.nvmrc`, `.node-version` | the first line: `20`, `v20.11.0`, `lts/iron`, `lts/*`, `node` |
| `package.json` | `engines.node` (an npm range such as `>=18 <21` or `^20.1.0`) and `volta.node` |
| `.python-version` | the first line: `3.12` matches any 3.12.x, `3.12.4` only that one |
| `.tool-versions` | `nodejs`, `python`, `dotnet-core`, `golang`, `rust`, `java`; any of the versions listed will do |

**`global.json` is judged the way `dotnet` judges it.** The SDK that `rollForward` would select is
worked out from the installed SDKs with the .NET host's own rules: `disable` needs the exact version;
`patch` and `latestPatch` stay in the feature band (`10.0.1xx`); `feature`, `minor` and `major` take
the lowest band that is new enough, inside the same major.minor, the same major, or anywhere;
`latestFeature`, `latestMinor` and `latestMajor` take the highest. No `rollForward` means
`latestPatch`. Previews count unless `allowPrerelease` is `false`. The tests include a table recorded
from the real `dotnet` command, policy by policy.

A pin DevDash cannot read (a virtualenv name, a range it does not understand) is never reported: a
finding always means the version was looked for and is not there. A machine whose agent is older than
0.6.0 sends no list of what is installed, and nothing is said about its repos.

Settings, on each machine, under `Agent:Toolchains`: `Enabled` (`true`), `IntervalHours` (6),
`TimeoutSeconds` (10).

## Dependency health

Each repo's page has a **Dependencies** table (known vulnerabilities by severity, how many packages
are outdated, the top few names with their advisory links), the repo lists show an **N vulnerable**
chip, and a high or critical vulnerability is a Cleanup finding.

The agent works them out in the background, one repo at a time and at low priority:

- **.NET:** where the repo has a solution or project at its top (else in `src/`), the agent reads
  what restore already wrote, `obj/project.assets.json`, and compares the resolved packages with
  nuget.org's published vulnerability data and version lists. It does not run `dotnet` in the repo:
  that would let the repo's `global.json` choose the SDK (its `sdk.paths` can point inside the repo),
  have MSBuild evaluate the repo's own build files, and send your feed credentials to whatever feeds
  its `nuget.config` names. A repo that has not been restored is shown as "not restored" and left
  alone.
- **npm:** `npm audit --json` and `npm outdated --json`, only where `package-lock.json` (or
  `npm-shrinkwrap.json`) and `node_modules` both exist, with `npm` and `node` found outside the repo.

What it never does: restore, install, `audit fix`, or anything else that changes a repo or downloads
packages. npm is started directly with fixed arguments (on Windows as `node npm-cli.js`, not through
`npm.cmd`), and each tool run or nuget.org request is stopped after 2 minutes. Only counts and at most
10 package names with advisory IDs are sent to the hub: no package sources, no paths, none of the
tools' own output. Results are kept in the agent's state folder (`agent-deps.json`, beside the size
cache), so a restart does not start the day's checks again.

Each repo is checked once a day. When nuget.org or the npm registry cannot be reached, the last good
answer stays on the page and the agent tries again in 2 hours. A result shows up with the next scan.

This is **on by default**. It asks nuget.org about the packages your .NET repos use, and `npm audit`
talks to the registry the repo's `.npmrc` names, so if you scan clones of code you do not trust, or
would rather not send package lists anywhere, turn it off on that machine:

```sh
devdash-agent install --no-deps        # or "Agent": { "Dependencies": { "Enabled": false } } in agent.json
```

Other settings under `Agent:Dependencies`: `IntervalHours` (24), `RetryHours` (2), `TimeoutSeconds`
(120), `StartDelaySeconds` (120), `PauseSeconds` (5). Other ecosystems (pip, cargo, go) are not checked.

## Disk

The **Disk** page (in the navigation and ⌘K) shows, per machine, where the disk goes outside your
repositories: the developer caches by size, with what each one is, what cleaning it does, whether it
comes back by itself, when it was last written, and how much cleaning would free. It also lists the
.NET SDKs installed, with the working trees each one serves (each `global.json` resolved the way
`dotnet` would), marking the rest "unused", and the 10 working trees with the most build output.

The agent (0.8.0 or newer) measures these about every 6 hours, in the background, and keeps the result
in `agent-disk.json` so a restart does not measure again. It finds each cache from the tool that owns
it or from a fixed place, never from anything the hub sends:

| Cache | Found by | What **Clean** runs |
|---|---|---|
| NuGet packages, NuGet HTTP cache | `dotnet nuget locals all --list` | `dotnet nuget locals global-packages --clear`, `… http-cache --clear` |
| npm cache | `npm config get cache` | `npm cache clean --force` |
| pnpm store | `pnpm store path` | `pnpm store prune` |
| Xcode DerivedData (macOS) | `~/Library/Developer/Xcode/DerivedData` | moves each folder in it to the Trash |
| Simulators (macOS) | `~/Library/Developer/CoreSimulator` | `xcrun simctl delete unavailable` |
| Docker images, Docker build cache | `docker system df` | `docker image prune -f`, `docker builder prune -f` (dangling only, never `-a`) |
| Homebrew cache | `brew --cache` | `brew cleanup -s` (also removes old versions of installed formulae) |
| Yarn, Gradle, Maven, Xcode Archives, iOS DeviceSupport, Docker volumes, .NET SDKs | fixed folders, `docker system df`, every `dotnet` found | nothing: report only |

**Clean** is an [agent action](actions.md#running-a-fix-from-the-dashboard-agent-actions): it needs
actions on for that machine, shows exactly what will run, and waits for you to confirm. The hub sends
only which cache; the agent finds it again and runs its own fixed command. Anything that holds data
(Docker volumes, Xcode archives, SDKs) has no Clean button at all.

Settings, on each machine, under `Agent:Disk`: `Enabled` (`true`; `--no-disk` sets it to `false`),
`IntervalHours` (6), `StartDelaySeconds` (90), `TimeoutSeconds` (120, per cache), `Skip` (cache ids to
leave out, such as `DockerImages`). Sizes are apparent sizes: hard-linked stores such as pnpm's can
report more than cleaning frees.

## Dev servers

With every push the agent (0.8.0 or newer) lists the processes listening on a TCP port and keeps those
working inside a scanned repository, or that are a well-known dev tool (`node`, `dotnet`, `python`,
`vite`, `next-server`, `uvicorn` and the like). Desktop apps' listeners are left out, and coding agents,
editors and language servers (Claude, Codex, T3, VS Code, Cursor, Rider…) are never listed, even inside
a repo, so a Stop button can never end your coding session. Secrets on command lines (`--token x`,
`API_KEY=x`, passwords in URLs) are masked before they leave the machine.

- The **Overview** shows "Running: widget — dotnet on :5001, 3 days" for servers in your repos.
- A **repo page** has a Running table with **Stop**.
- The **Machines** page lists every server on each machine, tools outside repos included.
- A **port clash** (servers of different repos, on any machine, on the same port) and a server running
  for more than 7 days are flagged.

**Stop** is an [agent action](actions.md#running-a-fix-from-the-dashboard-agent-actions): actions on,
confirmed first. The agent stops the process only if it is still running with the same start time and
command line you were shown (so a recycled process id is refused), and is working inside that
repository. It sends SIGTERM, never SIGKILL; on Windows it asks the window to close, then terminates
that one process (not its children) if it is still running after 5 seconds.

How it lists them: `lsof` and `ps` on macOS, `/proc` on Linux, one PowerShell call on Windows (else
`netstat`, which gives no command lines, so nothing is stoppable). The list is as fresh as the last
push. Settings under `Agent:DevServers`: `Enabled` (`true`; `--no-dev-servers` sets it to `false`),
`MaxServers` (50), `StopWaitSeconds` (5), `Ignore` (more program names never to list).

## Agent health

The Machines page has an **Agent health** section (agents 0.9.0 or newer): for each machine, what its
last full scan cost and what went wrong in it. A machine with something to look at is shown open.

- **Last full scan**: when, how long it took, how many git calls it made and how many timed out, and
  how many entries were scanned again on their own after git timed out (see
  [How long scans take](agent.md#how-long-scans-take)).
- **Last scan error**: the last time a full scan failed outright, and why. While it is newer than the
  last scan that worked, the machine is marked "last scan failed": the agent sends its last snapshot
  again with the error, so you see that it is failing rather than a dashboard that just stops changing.
- **Slowest entries** and **Most time spent on**: the five slowest top-level entries, and the five
  commands or steps that took the most time added up over the scan (entries are scanned side by side,
  so these add up to more than the scan took).
- **Stale or unreadable**: entries the last scan could not read, with git's reason. A stale one is
  shown as it was last read and is never called safe to remove; an unreadable one was never read.
- **Fetches failing**: repositories whose automatic fetch is failing, one row per repository (its
  worktrees share it), with the kind of problem (sign-in failed, remote not found, could not reach the
  remote, timed out), git's message, when a fetch last worked and when the agent tries again. Ahead
  and behind counts, gone branches and "on a remote" for those repositories are as of the last fetch
  that worked.

An older agent sends none of this: its stale entries are still listed, with a note to update it. The
agent keeps fetch state in memory, so after it restarts a repository's failures are counted afresh.
