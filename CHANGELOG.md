# Changelog

What changed in each release of DevDash, newest first. The release workflow publishes a version's
section below as that GitHub release's notes, and refuses to release a version that has no section
here. [PLAN.md](PLAN.md) has the design behind each feature.

The agent and the hub share one version number. Agents update themselves (see
[docs/agent.md](docs/agent.md#updating-the-agent)); the hub is updated with `docker compose pull`.

## Unreleased

## 0.9.0 (2026-12-09)

Safer actions on the agent, scans that are timed and cheaper, a tidier hub, and the Local page as a
view across machines. Update the hub first, then the agents. On each Mac installed before 0.9.0, run
`devdash-agent install` once after it updates, so its service stops running at background priority.

Agent action safety (agent and hub):
- Local git commands that change a repository (a fast-forward, removing a worktree, deleting branches,
  pruning worktrees, dropping a stash) get their own timeout, `Agent:Actions:WriteTimeoutSeconds`
  (900 seconds), instead of the 30-second read timeout that could kill git part-way through a large
  checkout. When the agent is stopped during one, it waits up to 15 seconds for it to finish; if git
  still has to be stopped, macOS and Linux ask it to stop first so it removes its lock files, and the
  result names any `index.lock` left behind.
- An archive that was written and checked is kept when the folder cannot then be moved to the trash.
  The action reports "archived, folder not removed", and the hub lists the archive so it can be
  restored. Before, the archive was deleted.
- Archiving a project that contains a socket or a named pipe (git's fsmonitor socket, a dev server's)
  no longer fails or hangs the agent: they are left out and listed as skipped in the manifest.
- On Windows, removing or archiving a project is refused when a path in it is too long for the Recycle
  Bin (a deep `node_modules`): Windows would have deleted it for good. Delete the build output first,
  or set `Agent:Actions:TrashDirectory`.
- Git and toolchain commands no longer hang the scan when a program they started (a credential helper
  daemon, an ssh connection kept open) holds their output open after they exit: the agent stops reading
  after 5 seconds and logs it.

Scan cost and agent health:
- The Machines page has an **Agent health** section for each machine: when its last full scan ran and
  how long it took, the slowest entries, the commands that took the most time, git timeouts, the last
  scan error, entries shown stale or unreadable and why, and repositories whose fetch is failing. The
  MCP `list_machines` tool carries the same as `health`. Agents before 0.9.0 send none of it; the page
  says to update them.
- A full scan that fails outright is reported on the dashboard ("last scan failed", with the error)
  instead of the machine's data just going stale.
- A failed `git fetch` is tried again after 10 minutes, then 20, 40… up to the fetch interval, instead
  of waiting the whole interval (4 hours). A failed fetch is no longer shown as the time of the last
  fetch: git empties `FETCH_HEAD` when a fetch starts, and its time was taken for a fetch that worked.
- An entry whose git calls time out while four entries are scanned at once is scanned again on its
  own before it is shown stale.
- Scans start fewer processes: each working tree's branches, tags and remote branches come from one
  `git for-each-ref` instead of up to seven git calls. T3 Code is asked about a repository it says is
  in no project once an hour instead of every scan (`Agent:T3:NoProjectRecheckMinutes`), and thread
  details are read two at a time.
- On macOS the agent's service is installed at launchd's standard priority instead of `Background`,
  which had slowed it and every git it started about five times (scans of 12 seconds took minutes,
  and git timed out on a busy machine). An update does not rewrite the service definition: run
  `devdash-agent install` once on each Mac installed before 0.9.0.

Hub UI (PLAN.md §30):
- Forgetting a machine or a removed project, and revoking an agent key or an MCP token, now ask first
  and say what is lost. Forgetting an archived project says that Restore will no longer be offered and
  where the archive file stays.
- Dialogs keep focus inside, close on Escape and give focus back to the button that opened them. A
  click on the backdrop no longer throws away an edited prompt or a typed path: it closes the dialog
  only when nothing in it has been changed.
- A machine that is offline says "offline · seen 3d ago" beside its name on Safety, Cleanup, the repo
  page and the Overview, and its rows are muted. Overview tiles say how much of their count comes from
  offline machines.
- "Start in T3" on the Issues page no longer ends the session when GitHub is slow: it shows "Reading
  the issue…", and if the comments cannot be read the dialog says so. A failure in any button now shows
  a message with Try again in place of the page, rather than "An unhandled error has occurred".
- When a page cannot refresh itself it says so, with Try again, instead of silently stopping.
- Primary buttons and the error bar are readable in the dark theme. The reconnect dialog follows the
  theme.
- A click or tap on a greyed-out button says why beside it, and a "failed on …" chip opens what the
  agent reported. Buttons are bigger on touch screens.
- A tab that loses its connection (a laptop asleep, a locked phone) gets its page back as it was for
  up to 12 hours, including a half-written prompt or unsaved settings.
- The Overview's review-request count matches the GitHub badge. Issues assigned to you or mentioning
  you are called "My issues". The ⌘K palette lists the Claude / MCP page. Open in T3 opens straight
  away on every page, as it did from the palette.
- The Issues page shows the GitHub error (a missing token, say) instead of waiting for ever.
- A copy button clicked twice quickly no longer stays on "Copied".
- The repo page no longer redraws itself every second while a refresh is counting, and it and Where I
  left off load once when opened, not twice.

Local, across machines:
- Two new filters: **Differs across machines** (different branches, the same branch at different
  commits, or behind on one machine and not another, said in words in the row) and **Only on one
  machine** (with whether that copy is fully pushed, from the Safety verdict).
- Every filter, toggle and the search box are now in the address, so a view can be bookmarked and
  survives a reconnect.
- A machine that has not reported recently says "offline · seen 3d ago" in its column header and its
  column is muted; its data is labelled as old wherever it is compared.
- **Clone here** in a blank cell clones a hosted repo onto that machine from the URL another machine
  uses, into its first scan root (the folder can be changed). The agent takes the clone only from a
  host and owner it already has a repo from (another repo of an organisation that machine already
  works with), over https or ssh; anything else is refused and has to be cloned by hand. Agents before
  0.9.0 show the button disabled with "update the agent".
- **Bring up to date** in each machine's column header fast-forwards every repo there whose
  checked-out branch is behind, after a list to untick from, and shows each repo's progress and
  result as the agent works through them one at a time.
- A merge, rebase, cherry-pick, revert, `git am` or bisect left in progress, and a stale
  `index.lock`, show as a chip on Local and the repo page (agents from 0.9.0), and Bring up to date
  leaves such a repo out.

## 0.8.4 (2026-12-08)

Fixes from a full review: places the dashboard could lead to lost work, scans that failed under
load, hub reliability, and a built-in backup. Update the hub first, then the agents; the agent-side
fixes apply once each agent is updated.

Safety:
- The "untouched repo" finding uses the Safety page's verdict and no longer offers `rm -rf`.
- A branch whose upstream is gone is only offered a forced delete when the scan proved a squash
  merge, and that delete only runs if the branch has not moved. Unproven branches get Inspect only.
- Every `git status` call sets its own flags, so git config cannot hide untracked or ignored files.
  The scan also reports files marked skip-worktree or assume-unchanged, and nested repositories
  that have no `.gitmodules` entry.
- Removing a worktree is offered only when its own scan says safe, and the agent refuses one with
  changes, untracked files or ignored files that are not build output. "Remove N safe projects"
  takes safe repositories only, never linked worktrees.
- An archive leaves a folder out only when git reports it as ignored and nothing tracked is inside.
- A copied cleanup script checks the host name before it runs, and no fix commands are offered for
  an offline machine or a stale entry.
- Squash detection no longer trusts the patch-by-patch proof when the branch has a merge commit.
- The MCP `safe_to_remove` tool says whether the machine is online, when it was last scanned and
  fetched, and never to delete by hand.
- A Run dialog on a repository page keeps the finding and machine it was opened for.

Agent:
- A scan failure costs one entry, not the whole machine. An entry that could not be read keeps its
  last good state, shown as stale, and is never called safe or an orphaned worktree.
- Rescans after file changes are throttled per entry (at most once a minute, backing off to five)
  and no longer re-read machine facts or T3 Code. Commits and branch changes are now noticed at once.
- A just-updated agent confirms itself with a quick call to the hub instead of a full scan, and is
  not rolled back while the hub cannot be reached.
- One action is taken per claim. Results the hub did not take are kept in
  `agent-unreported.json` and sent again.
- An unexpected error in a background loop no longer stops the agent. It exits 1 if a loop does
  fail and 78 when `agent.json` is malformed, so every service manager restarts it.
- `devdash-agent install` accepts `--no-disk` and `--no-dev-servers`, as `run` does, and warns
  when a scan root does not exist.
- The install scripts accept `DEVDASH_VERSION` as `0.8.3` as well as `v0.8.3`, and `install.sh`
  says how to put `~/.local/bin` on your `PATH` when it is not.

Hub:
- Daily backups of the database and keys in `/data/backups` (the newest 7 are kept), a "Back up
  now" button and downloads on the Machines page, and a `restore` command. See
  [docs/backup.md](docs/backup.md). New alerts: "Hub disk low" and "Hub backup failed".
- Each action has its own lease, a result that arrives late replaces the "failed", and a removal
  whose result never came keeps its record until a scan confirms the folder is gone.
- An unexpected error in a background poller no longer stops the hub.
- A GitHub poll that partly fails keeps the previous answer for the failed part and says it is
  stale. Repositories that answer "forbidden" are rechecked every 6 hours, not every poll.
- Alerts that could not be delivered are retried hourly instead of being dropped, "T3 done" is
  sent once, and T3 alerts are not repeated when T3 Code restarts.
- Issue threads: a start no agent claimed is tried again; write-back applies only to threads
  started after it was switched on.
- The database carries a schema version. The hub refuses to start on a database from a newer
  version, with a message saying so.
- `docker-compose.yml` has health checks for both containers, starts the hub once Tailscale is
  healthy and restarts it with Tailscale, and rotates container logs. `ANTHROPIC_API_KEY` is gone
  from the compose file and `.env.example`: nothing read it.
- `.env.example` defaults `TZ` to UTC and explains what it changes.

Project:
- The README is now a short install guide; the feature reference moved to [docs/](docs/).
- Releases: the hub image's `latest` and version tags move only after every check has passed; the
  image is started and probed in CI and before a release; tests run on Linux, macOS and Windows
  before a release; a tag must be on `main`, have green CI and match `Directory.Build.props`;
  release notes come from this file.
- `CONTRIBUTING.md`, `SECURITY.md`, issue templates, and Dependabot for the Docker base images.

## 0.8.3 (2026-11-21)

Agent:
- The dependency check can read nuget.org's vulnerability data again: nuget.org serves it
  gzip-encoded whether or not that was asked for, and 0.8.2 could not read it.

## 0.8.2 (2026-11-20)

Security review fixes.

Hub:
- Listens on `127.0.0.2` and trusts Tailscale identity headers only on that address. In userspace
  mode `tailscaled` forwards direct tailnet connections to `127.0.0.1`, which let any device on the
  tailnet sign in as anyone. If you keep your own `serve.json`, point it at `http://127.0.0.2:8080`.
- Refuses cross-site browser requests (API POSTs, the Blazor WebSocket).
- An unbound agent key cannot take over a machine another live key owns.
- Every outside link is http or https only.
- Warns on every page when `DEVDASH_ALLOWED_USERS` is empty.
- Issue threads: strangers' comments are left out of automatic starts, the untrusted-text markers
  are random and the text inside them normalised, internal repositories count as public, and the
  newest label events are read first.
- Alerts: changing an address clears its secret; link-local and cloud metadata addresses are refused.
- GitHub lookups of repositories that agents report are capped and cached.

Agent:
- The dependency check reads `project.assets.json` and nuget.org instead of running `dotnet` inside
  repositories (a `global.json` `sdk.paths` could make that run the repository's own code).
- Every git call is hardened; network commands and `git status` are refused where the repository's
  own config names a program to run (standard Git LFS excepted).
- Repository files are read only when they are regular files reached through no link.
- Restoring an archive refuses links that lead out of it, and hashes and unpacks one private copy.
- Starting a T3 thread from the hub needs `Agent:T3:AllowStartFromHub` (off by default).
- Stopping a dev server only stops listeners; removing a worktree only inside the scan roots.
- Credentials are stripped from remote URLs and error text; `agent.json` is mode 0600.

Project:
- GitHub Actions pinned to commit SHAs, kept current by Dependabot.
- `install.sh` no longer skips the signature check when `openssl` is missing.

## 0.8.1 (2026-11-20)

Hub:
- Three or more machines fit on laptop-width pages: GitHub chips under the repo name on Local,
  last seen under the host name on Machines, History charts two by two, a tile per machine on Disk.

## 0.8.0 (2026-11-20)

Hub:
- Where I left off: recently touched projects across machines, with recently edited paths, pull
  requests and T3 threads.
- Tags, notes and pins on repositories, and quiet tags.
- History: daily rollups kept 180 days, "since yesterday", charts and sparklines, at-risk alerts
  that know how long work has been at risk, and an MCP `history` tool.
- Disk: developer caches per machine, with cleaning recipes the agent can run (`CleanCache`).
- Dev servers: listening dev servers mapped to their repositories, with a checked `StopDevServer`
  (coding agents and editors are never listed).
- Branch map: long merged branches drawn as collapsed rows, paging, proof of squash and rebase
  merges, and every remote branch offered for Start from (now a dropdown).

Agent:
- Archive a project (a verified `.tar.gz` or `.zip`, then the folder to the trash) and restore it.
- Measures developer caches and lists listening dev servers (`--no-disk`, `--no-dev-servers`).
- `devdash-agent update` plans the service restart before installing.

## 0.7.0 (2026-11-20)

Agent:
- Scans `~/.t3/projects` by default and reports T3 Code threads per repository and the worktrees
  T3 owns; runs the Open in T3 and start-a-thread actions.

Hub:
- T3 threads on repo pages and the overview, Ask Claude in T3 and Fix in T3.
- An Issues page with Start in T3, and an opt-in label trigger (labeller and author checks, strict
  de-duplication, optional write-back to the issue).
- Two T3 alerts: a thread needs input, a thread is done.
- An MCP server at `/mcp` with hashed, revocable tokens: read tools, including T3 threads and
  issues, and a few safe actions for read+actions tokens.

## 0.6.1 (2026-11-20)

Hub:
- Branch map rows are newest first, like `git log --date-order`, so branches worked on beside the
  trunk interleave with it by date.
- Features that need a 0.6.0 agent check for at least 0.6.0, not exactly 0.6.0.

## 0.6.0 (2026-11-20)

Hub:
- Safety page: work that exists on one machine only, and projects clean enough to remove.
- Remove a project to the machine's trash (re-checked by the agent after a fetch), re-clone it
  later, clean build output, fast-forward pull and push of one branch.
- Alerts to a webhook, ntfy or Home Assistant, de-duplicated in the database.
- Pull request and CI chips on the branch map.
- Toolchain inventory and pinned-version checks, daily dependency health, an activity heatmap, and
  a ⌘K / Ctrl+K command palette.
- Branch map: merged branches join the trunk where they were merged, hide-merged follows the drawn
  trunk, exact ahead counts across devices.
- Linked worktrees grouped under their repository; untracked files that look like secrets flagged.

## 0.5.0 (2026-11-19)

- Refresh one project from the dashboard: the agent rescans that folder (and fetches, if it fetches
  at all) without waiting for the next full scan. Read-only, so it needs no `--enable-actions`.
- Requests reach the agent at once: the agent's claim request waits on the hub (`?wait=25`) instead
  of polling every 30 seconds.

## 0.4.0 (2026-11-19)

- Branch map: a cross-device git tree on each repo page, from a compact commit graph each agent
  sends per repository. In a git-flow repository it follows `develop`.

## 0.3.1 (2026-11-19)

Agent:
- A build folder deleted by hand drops out of the cached sizes at the next scan instead of a day later.

## 0.3.0 (2026-11-19)

Hub:
- Overview "Today" list and a tidy-up summary for work idle over 90 days; Cleanup by rule or by
  repo with filters kept in the address, bulk snooze and dismiss; GitHub tabs; sorting and filters
  on Local; a paged audit trail; global search; sidebar counts; phone layouts.

Agent:
- Partial clones' remotes are read correctly (they showed no remote and were never fetched).

## 0.2.0 (2026-11-19)

- Agents update themselves: `devdash-agent update`, and Update / Update all in the dashboard.
- Releases are signed (`checksums.txt.sig`, ECDSA P-256), checked against a key built into the
  agent and the install scripts. Unsigned, tampered, older or replayed releases are refused.
- The new version is test-run before the swap, the previous one is kept, and the agent rolls back
  if the new version does not report to the hub.
- Update modes `off`, `notify` (default) and `auto`, separate from agent actions.
- The hub says when a newer release is available.

v0.1.0 agents cannot update themselves: run the install script once on each of them.

## 0.1.0 (2026-11-18)

First release.

- `devdash-agent` scans code folders with git, pushes snapshots to the hub, and installs itself as
  a per-user service (launchd, a scheduled task, systemd).
- The hub: an ASP.NET Core and Blazor dashboard on SQLite; GitHub pull requests, issues and recent
  repositories across your orgs; cleanup findings with commands to inspect and fix.
- Opt-in agent actions: typed, allowlisted git operations, confirmed in the dashboard and checked
  again by the agent before they run.
- The hub as a Docker image beside a Tailscale container (an ephemeral node, `tailscale serve`
  HTTPS and identity headers).
- Release binaries for macOS, Linux and Windows, and a multi-architecture hub image.
