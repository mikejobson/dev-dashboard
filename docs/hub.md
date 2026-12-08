# The hub

The [README](../README.md#install-the-hub) has the steps to install the hub. This page explains how it
runs, how to configure it, and how to look after it.

## How it runs

The hub runs as two containers, from `docker-compose.yml`: Tailscale, which joins your tailnet as its
own ephemeral node, and the hub, which shares Tailscale's network and listens on `127.0.0.2:8080` only.
`tailscale serve` (configured by `deploy/tailscale/serve.json`) provides HTTPS with a tailnet
certificate and tells the hub who you are, so there is no login page and no port is published on the
host. (Not 127.0.0.1: in userspace mode Tailscale hands a tailnet device's direct connection to the
node's own IP to 127.0.0.1, and the hub only trusts the identity headers on connections that arrive at
127.0.0.2, which only `serve` uses. If you keep your own `serve.json`, point it at
`http://127.0.0.2:8080`.)

The image is `ghcr.io/mikejobson/dev-dashboard-hub`, for amd64 and arm64. `DEVDASH_VERSION` in `.env`
picks the release (`latest`, or a version such as `0.8.3`). To build the hub from your checkout
instead: `docker compose up -d --build`; afterwards, `docker compose pull` puts the published image
back.

**Who can sign in:** identity headers are trusted only when they arrive from the local proxy.
Tagged devices are refused, and agents authenticate with their API keys instead. Set
`DEVDASH_ALLOWED_USERS` in `.env` to your Tailscale login: whoever can open the dashboard can queue
actions on your machines. While it is empty, any user of your tailnet (including users of nodes shared
into it) can sign in, and every page says so.

**What the hub can reach.** Because Tailscale runs in userspace mode, the hub itself cannot open
connections to tailnet addresses or resolve MagicDNS names. It reaches GitHub and anything else on the
Docker host's ordinary network. That matters for alerts: see
[where the hub can send to](alerts.md#channels).

## Configuration

`.env` (copied from `.env.example`, which explains each line) holds the settings compose passes in:

| Setting | What it is |
|---|---|
| `TS_AUTHKEY`, `TS_EXTRA_ARGS`, `TS_HOSTNAME` | how the Tailscale container joins your tailnet, and its name (`devdash` by default) |
| `DEVDASH_ALLOWED_USERS` | the Tailscale logins allowed to use the dashboard, separated by commas |
| `GITHUB_TOKEN`, `GITHUB_ENABLED` | the GitHub token, and whether to poll GitHub at all (see [GitHub](github-and-t3.md#github)) |
| `DEVDASH_PUBLIC_URL` | the address you open the dashboard at, so alerts and the MCP page can link to it |
| `DEVDASH_VERSION` | which hub image to run |
| `TZ` | the hub's time zone (default `UTC`): when quiet hours start and end, when the digest is sent, and where one day ends for Left off, Since yesterday and History |

Every other hub setting can be given as an environment variable: `:` in a setting's name becomes
`__`, and list entries are numbered (`GitHub:ExcludeOrgs` becomes `GitHub__ExcludeOrgs__0`,
`GitHub__ExcludeOrgs__1`…). Put them in a `docker-compose.override.yml` beside `docker-compose.yml`
rather than editing the tracked file, so a `git pull` never conflicts with them. Compose reads the
override file automatically:

```yaml
services:
  hub:
    environment:
      Hub__Alerts__QuietHours__Enabled: "true"
      Hub__History__RetentionDays: "365"
      GitHub__ExcludeOrgs__0: some-org
```

Then `docker compose up -d`. Settings are described where the feature is: [alerts](alerts.md#settings),
[GitHub](github-and-t3.md#github), [agent updates](agent.md#updating-the-agent) (`Hub:Updates`),
[actions](actions.md#running-a-fix-from-the-dashboard-agent-actions) (`Hub:Actions:Enabled`),
[MCP](mcp.md) (`Hub:Mcp`), [tags](overview.md#tags-notes-and-pins) (`Hub:Tags:QuietTags`) and
[history](overview.md#history) (`Hub:History`). Settings on the Alerts and Issues pages are saved in
the hub's database and win over configuration.

## Health and restarts

Both containers have a health check, so `docker compose ps` shows whether each is healthy. Tailscale's
reports healthy once the node has a tailnet address (it uses the image's own health endpoint, on
`127.0.0.3:9002` so that nothing on the tailnet can reach it). The hub's checks that the hub answers
`/healthz` and that it can reach the Tailscale container's health endpoint. Compose starts the hub
only once Tailscale is healthy. Container logs are rotated (three files of 10 MB each).

**If the hub is unhealthy after Tailscale restarted.** The hub lives inside the Tailscale container's
network namespace. When that container restarts by itself (it crashed, or Docker restarted it), it
gets a new namespace and the hub is left behind in the old one: the dashboard stops answering and the
hub shows as unhealthy. Restart the hub to fix it:

```sh
docker compose restart hub
```

Restarts that compose makes itself (`docker compose restart tailscale`, or `docker compose up -d`
recreating Tailscale) restart the hub too, through `depends_on: restart: true`.

## Updating

```sh
docker compose pull && docker compose up -d
```

With `DEVDASH_VERSION=latest` this moves to the newest release; with a version, change it in `.env`
first. The database is upgraded in place on start. The dashboard says when a newer release is out.
If you cloned the repository to get `docker-compose.yml`, `git pull` brings its changes too.

## Data and backups

State lives in two Docker volumes:

- `devdash-data` (mounted at `/data`) holds the SQLite database and the data-protection keys in
  `/data/keys`. The keys decrypt the alert secrets saved on the Alerts page, so back the two up
  together: a database restored without its keys works, but the saved secrets have to be entered
  again.
- `tailscale-state` holds the node key and HTTPS certificate. Keeping it means a restart reuses the
  same node, so the host name doesn't drift to `devdash-1` and no new certificate is requested. The
  node is still ephemeral: once it has been offline for a while, Tailscale removes it, and it rejoins
  with `TS_AUTHKEY` on the next start.

How to back up and restore the hub is in [docs/backup.md](backup.md).

## Uninstalling

From the folder with `docker-compose.yml`:

```sh
docker compose down          # stop and remove the containers; the volumes (your data) stay
docker compose down -v       # also delete the volumes: the database, keys and Tailscale state
```

The Tailscale node is ephemeral, so it leaves your tailnet by itself; you can also remove it at once
from the admin console's Machines page. If you created an OAuth client or auth key only for DevDash,
revoke it in the admin console, and revoke the GitHub token you gave the hub.
