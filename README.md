<img src="assets/icon.svg" width="64" height="64" alt="">

# Dev Dashboard

Created in [T3 Code](https://t3.codes).

DevDash is a self-hosted dashboard for the code folders on all your machines. It shows what is only
on one machine and not pushed anywhere, what is safe to delete, which branches have drifted apart
between machines, your GitHub pull requests and issues, and what is worth cleaning up. It can also
run safe fixes for you: push a branch, clean build output, move a finished project to the trash.

It has two parts:

- **the hub**, a web dashboard you run in Docker beside a Tailscale container, so it is reachable only
  from your tailnet, over HTTPS, with no login page and no open ports;
- **the agent**, `devdash-agent`, a small background program on each machine that scans your code
  folders with git and reports to the hub. It reads; it changes nothing in your repositories unless
  you turn on actions for that machine.

<!-- Screenshot: the Overview page goes here. -->

## What you need

- **A machine to run the hub** with Docker and Docker Compose: a home server, a NAS, a small VPS or
  your own computer. amd64 and arm64 images are published.
- **A [Tailscale](https://tailscale.com) tailnet** with MagicDNS and HTTPS certificates turned on
  (admin console, DNS page).
- **Tailscale on every machine that runs an agent**, logged in to the same tailnet: the agent talks
  to the hub at its tailnet address.
- **git** on every agent machine. Agents run on macOS, Linux (glibc, x64 or arm64) and Windows; they
  need no .NET install.
- Optionally, **a GitHub token** for the pull request, issue and CI views.

## Install the hub

On the Docker machine:

```sh
git clone https://github.com/mikejobson/dev-dashboard.git
cd dev-dashboard
cp .env.example .env
```

Edit `.env` (each setting is explained in the file):

- `TS_AUTHKEY`: a Tailscale auth key or OAuth client secret, so the hub can join your tailnet.
- `DEVDASH_ALLOWED_USERS`: your Tailscale login. Whoever can open the dashboard can queue actions on
  your machines, so set this.
- `GITHUB_TOKEN`: a fine-grained token with read-only Metadata, Contents, Pull requests and Issues is
  enough (`gh auth token` also works, but can write to every repo you can).
- `DEVDASH_PUBLIC_URL`: `https://devdash.your-tailnet.ts.net`, so alerts can link back.
- `TZ`: your time zone, such as `Europe/London` (default `UTC`).

Then start it:

```sh
docker compose up -d
docker compose ps        # both containers should become "healthy" within a minute
```

Open `https://devdash.your-tailnet.ts.net` (the name is `TS_HOSTNAME`, `devdash` by default, and your
tailnet's name) from any device on your tailnet. More: [docs/hub.md](docs/hub.md).

## Create an agent key

Each agent needs an API key. On first start the hub prints one, once:

```sh
docker compose logs hub | grep ddk_
```

Copy it straight away: `docker compose down` deletes those logs and the key is not printed again.
Better, issue one key per machine on the **Machines** page, where you can also revoke them.

## Install an agent

On each machine whose code you want on the dashboard, with your hub's address and a key:

**macOS and Linux**

```sh
curl -fsSL https://raw.githubusercontent.com/mikejobson/dev-dashboard/main/scripts/install.sh \
  | sh -s -- --hub-url https://devdash.your-tailnet.ts.net --api-key <key>
```

**Windows** (PowerShell, no administrator rights)

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/mikejobson/dev-dashboard/main/scripts/install.ps1))) --hub-url https://devdash.your-tailnet.ts.net --api-key <key>
```

The script downloads the agent for your system, checks its checksum and the release signature,
installs it as a background service that runs as you (a launchd agent, a systemd user unit, or a
scheduled task), and starts it. It scans `~/Developer` (and `~/.t3/projects` if you use T3 Code); add
`--root <path>` once per folder to scan others instead.

The program goes in `~/.local/bin` (Windows: `%LOCALAPPDATA%\DevDash\bin`, added to your `PATH`). On
macOS, and some Linux systems, `~/.local/bin` is not on your `PATH`: the script says so and prints the
line to add to your shell profile. Until then, use `~/.local/bin/devdash-agent` in the commands below.

On Linux the service runs while you are logged in; `sudo loginctl enable-linger $USER` keeps it
running after you log out. More, including what the agent runs in your repositories:
[docs/agent.md](docs/agent.md).

## What to expect

Within a minute of installing, the machine appears on the **Machines** page and its repositories on
**Local**. Over the next few minutes the background work fills in: folder sizes, toolchains,
dependency health, developer caches and running dev servers. GitHub data arrives with the hub's first
poll, within 5 minutes. After that the agent scans every 15 minutes, and a folder about 20 seconds
after files in it change.

Check an agent at any time with:

```sh
devdash-agent status      # configuration, whether the hub is reachable, the service state
devdash-agent logs        # where the logs are, and the latest lines
```

If the hub is not reachable, check that Tailscale is running and logged in on that machine, and that
`https://devdash.your-tailnet.ts.net/healthz` opens in a browser there.

## Turn on actions

Out of the box the dashboard only shows commands for you to copy. To let it run the safe ones on a
machine (push a branch, fast-forward a pull, delete merged branches, clean build output, move a
project that is safe to remove to the trash, archive a project, clean a developer cache, stop a dev
server), turn actions on, on that machine:

```sh
devdash-agent install --enable-actions
```

This saves the setting and restarts the service. Each action is shown with exactly what will run and
waits for you to confirm; the agent checks it again before running it. Nothing the hub sends can turn
actions on. The full list, and what keeps it safe: [docs/actions.md](docs/actions.md).

## Updating

**The hub:** `docker compose pull && docker compose up -d`, and `git pull` for changes to the compose
file. `DEVDASH_VERSION` in `.env` pins a version (such as `0.8.3`) instead of following `latest`.

**Agents** update themselves from signed releases, when you click **Update** (or **Update all**) on
the Machines page or run `devdash-agent update`. `devdash-agent install --updates auto` makes one
install new releases by itself. See [Updating the agent](docs/agent.md#updating-the-agent).

What changed in each release: [CHANGELOG.md](CHANGELOG.md).

## Backing up

The hub's state is in the `devdash-data` Docker volume: the SQLite database and the keys that decrypt
saved alert secrets. How to back up and restore it: [docs/backup.md](docs/backup.md). An agent's
configuration and API key are in `~/.config/devdash` on its machine.

## Uninstalling

**An agent:** `devdash-agent uninstall --purge` removes the service, its configuration, API key and
logs. Then delete the program (`~/.local/bin/devdash-agent`, or the `%LOCALAPPDATA%\DevDash\bin`
folder on Windows), and revoke its key on the Machines page; **Forget** there removes the machine's
data from the hub.

**The hub:** in the `dev-dashboard` folder, `docker compose down` removes the containers and keeps your
data; `docker compose down -v` deletes the data too. The Tailscale node is ephemeral and leaves your
tailnet by itself. Revoke the Tailscale key and GitHub token you created for it.

## Read more

| | |
|---|---|
| [docs/hub.md](docs/hub.md) | how the hub runs, configuration, health checks, updating, uninstalling |
| [docs/agent.md](docs/agent.md) | installing, commands and options, what the agent does to your repos, updates |
| [docs/safety.md](docs/safety.md) | what is at risk, what is safe to remove, removing, re-cloning and archiving projects |
| [docs/repos.md](docs/repos.md) | refreshing a project, the branch map, build output |
| [docs/overview.md](docs/overview.md) | activity, Left off, tags and notes, history, the command palette |
| [docs/machines.md](docs/machines.md) | toolchains, dependency health, disk, dev servers |
| [docs/actions.md](docs/actions.md) | cleanup findings and agent actions |
| [docs/alerts.md](docs/alerts.md) | alerts to Home Assistant, ntfy or a webhook |
| [docs/github-and-t3.md](docs/github-and-t3.md) | GitHub, T3 Code threads and GitHub issues |
| [docs/mcp.md](docs/mcp.md) | asking Claude about your machines over MCP |
| [docs/backup.md](docs/backup.md) | backing up and restoring the hub |
| [docs/development.md](docs/development.md) | running from source, tests, layout |
| [docs/releasing.md](docs/releasing.md) | for maintainers: releases and the signing key |
| [PLAN.md](PLAN.md) | the design record |
| [CONTRIBUTING.md](CONTRIBUTING.md), [SECURITY.md](SECURITY.md) | contributing, and reporting a security problem |

## Licence

MIT, see [LICENSE](LICENSE).
