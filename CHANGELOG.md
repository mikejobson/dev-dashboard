# Changelog

What changed in each release of DevDash, newest first. The release workflow publishes a version's
section below as that GitHub release's notes, and refuses to release a version that has no section
here. [PLAN.md](PLAN.md) has the design behind each feature.

The agent and the hub share one version number. Agents update themselves (see
[docs/agent.md](docs/agent.md#updating-the-agent)); the hub is updated with `docker compose pull`.

## Unreleased

Hub:
- `docker-compose.yml` has health checks for both containers, starts the hub once Tailscale is
  healthy and restarts it with Tailscale, and rotates container logs. `ANTHROPIC_API_KEY` is gone
  from the compose file and `.env.example`: nothing read it.
- `.env.example` defaults `TZ` to UTC and explains what it changes.

Agent:
- `devdash-agent install` accepts `--no-disk` and `--no-dev-servers`, as `run` does, and warns
  when a scan root does not exist.
- The install scripts accept `DEVDASH_VERSION` as `0.8.3` as well as `v0.8.3`, and `install.sh`
  says how to put `~/.local/bin` on your `PATH` when it is not.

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
