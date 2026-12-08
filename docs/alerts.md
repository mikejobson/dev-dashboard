# Alerts

The hub can tell you about things instead of waiting for you to look. The **Alerts** page lists what
is alerting now, the channels, the triggers, and a log of every delivery with what went wrong.

| Alert | When | Setting (under `Hub:Alerts:Triggers`) |
|---|---|---|
| Work that exists on one machine only | a working tree has had commits on no remote for 3 days or more (the [Safety](safety.md#safety) page's "at risk") | `AtRisk`: `Enabled`, `Days` (3), `Level` (`High`: commits on no remote; `Medium`: also uncommitted changes, stashes, local-only tags; `Low`: also untracked files) |
| A machine goes offline | its agent has not reported for 60 minutes | `MachineOffline`: `Enabled`, `Minutes` (60), `Ignore` (host names or machine ids to leave out, separated by commas: a laptop that sleeps every night) |
| A branch diverges across machines | the Cleanup page's "same repo diverged across machines" finding appears | `Diverged`: `Enabled` |
| CI turns red | checks fail on a pull request of yours | `CiFailed`: `Enabled`, `IncludeDrafts` (`false`) |
| An agent action fails | a fix, removal, clone or update queued from the dashboard fails (a failed Refresh does not alert) | `ActionFailed`: `Enabled` |
| Daily digest | once a day: "3 repos at risk, 12 safe to remove, 4.2 GB" | `DailyDigest`: `Enabled` (`false`), `Time` (`08:00`) |
| A T3 thread needs input | a [T3 Code](github-and-t3.md#t3-code-and-github-issues) thread the dashboard started is waiting for an answer or an approval | `T3NeedsInput`: `Enabled` (`false`) |
| A T3 thread is done | a thread the dashboard started opened a pull request, or settled | `T3Done`: `Enabled` (`false`) |

**Once, not every five minutes.** An alert goes out when its condition first becomes true and not
again while it lasts. When the condition clears (you push, the machine reports, CI goes green) the
hub forgets it, so the same thing happening again is a new alert. Set `RenotifyHours` to be reminded
every so many hours while it lasts; `0`, the default, means once. Snoozing or dismissing the Cleanup
finding for a diverged branch or a failing pull request silences its alert too. More than five new
alerts in one go (the first run, usually) arrive as a single summary. With **quiet hours** on, nothing
is sent between `Start` and `End`; what came up meanwhile is sent when they end, if it is still true.
The digest is sent at its own time regardless. An alert that reaches no channel is tried again, a
minute later and then at growing intervals, and every attempt is in the delivery log.

After a restart the hub gives every machine the full `Minutes` again before calling it offline: the
agents could not report while it was down.

The hub looks a few seconds after every snapshot, GitHub poll or action result, and every 5 minutes
besides (`EvaluateIntervalMinutes`).

### Channels

Set them up on the Alerts page, or in configuration. Each has a **Send test** button.

**Where the hub can send to.** In the Docker setup the hub shares the Tailscale container's network,
and that container runs Tailscale in userspace mode. In that mode other programs in the container
cannot open connections to tailnet addresses (`100.x.y.z`) without going through a proxy, and the hub
sends alerts without one (it checks the address it really connects to, so it never uses a proxy). The
container also uses Docker's ordinary DNS, so MagicDNS names (`homeassistant.your-tailnet.ts.net`, or a
bare machine name) and `.local` names do not resolve. What does work is anything the Docker host itself
can reach on its normal network:

- a LAN address, such as `http://192.168.1.20:8123` for Home Assistant (give it a fixed address in
  your router), or a name your normal DNS resolves;
- a public address: `https://ntfy.sh`, Home Assistant Cloud, a webhook service.

Link-local and cloud metadata addresses (`169.254.x.x` and the like) are always refused.

**Home Assistant.** DevDash posts to a
[webhook trigger](https://www.home-assistant.io/docs/automation/trigger/#webhook-trigger), and your
automation decides what happens. Make up a long random webhook ID, enter Home Assistant's address and
the ID on the Alerts page, and add an automation like this:

```yaml
automation:
  - alias: DevDash alert
    triggers:
      - trigger: webhook
        webhook_id: !secret devdash_webhook_id
        allowed_methods: [POST]
        local_only: true          # fine for a LAN address; false if the hub posts to a public address
    actions:
      - action: notify.mobile_app_your_phone
        data:
          title: "{{ trigger.json.title }}"
          message: "{{ trigger.json.message }}"
          data:
            url: "{{ trigger.json.url }}"       # tapping the notification opens the hub page
            tag: "{{ trigger.json.key }}"       # a reminder replaces the earlier notification
      # Only for the serious ones, e.g. commits that exist on one machine only:
      - if:
          - "{{ trigger.json.severity == 'high' }}"
        then:
          - action: light.turn_on
            target: { entity_id: light.desk }
            data: { color_name: red }
```

`trigger.json` is the body below. Home Assistant answers 200 to any webhook ID, known or not, so
**Send test** proves the address; watch the automation's trace to see it fire.

**ntfy.** Enter the server (`https://ntfy.sh` or your own), a topic, and an access token if the topic
needs one. The alert's title, text and priority are sent, tapping it opens the hub page, and a
failing pull request gets an **Open on GitHub** button. On a server without access control anyone who
knows the topic can read it, so pick one nobody could guess; DevDash treats it as a secret.

**Webhook.** A JSON `POST` to any address, with `Authorization: Bearer <token>` if you set a token:

```json
{
  "source": "devdash",
  "trigger": "at-risk",
  "severity": "high",
  "title": "widget on work-mac: 2 commits on feature/x not on any remote, oldest 4 days",
  "message": "Only on work-mac, in /Users/you/Developer/widget.",
  "url": "https://devdash.example.ts.net/safety",
  "path": "safety",
  "key": "at-risk:5d9e9560a396b73ebc0d8a9c",
  "count": 1,
  "time": "2026-11-20T08:00:00+00:00",
  "test": false
}
```

`trigger` is `at-risk`, `machine-offline`, `diverged`, `ci-failed`, `action-failed`, `digest`,
`summary` (several at once; `count` says how many) or `test`. `severity` is `info`, `warning` or
`high`. `key` is the same for the same condition every time. `link` is added when there is a page
outside the hub, such as the pull request. `url` is left out until the hub knows its own address:

```sh
Hub__PublicUrl=https://devdash.<your-tailnet>.ts.net     # DEVDASH_PUBLIC_URL in .env for docker compose
```

### Settings

Everything is under `Hub:Alerts`. For the Docker image, set them as environment variables, `Hub__Alerts__…`
(when running from source, `src/DevDash.Hub/appsettings.json` works too):

```sh
Hub__Alerts__Channels__HomeAssistant__Enabled=true
Hub__Alerts__Channels__HomeAssistant__Url=http://192.168.1.20:8123
Hub__Alerts__Channels__HomeAssistant__WebhookId=<the webhook id>
Hub__Alerts__Channels__Ntfy__Enabled=true
Hub__Alerts__Channels__Ntfy__Server=https://ntfy.sh
Hub__Alerts__Channels__Ntfy__Topic=<topic>
Hub__Alerts__Channels__Ntfy__Token=<optional access token>
Hub__Alerts__Channels__Webhook__Enabled=true
Hub__Alerts__Channels__Webhook__Url=https://example.com/hooks/<key>
Hub__Alerts__Channels__Webhook__Token=<optional bearer token>
Hub__Alerts__QuietHours__Enabled=true      # Start 22:00, End 07:00
Hub__Alerts__TimeZone=Europe/London        # for quiet hours and the digest; default: the hub's own (TZ, UTC unless set)
Hub__Alerts__RenotifyHours=24
Hub__Alerts__Enabled=false                 # switches all of it off
```

With docker compose, put the lines you want in a `docker-compose.override.yml` beside
`docker-compose.yml` (compose reads it automatically, and `git pull` never touches it), or simply use
the page. `Hub__PublicUrl` is already set from `DEVDASH_PUBLIC_URL` in `.env`.

```yaml
services:
  hub:
    environment:
      Hub__Alerts__Channels__Ntfy__Enabled: "true"
      Hub__Alerts__Channels__Ntfy__Server: https://ntfy.sh
      Hub__Alerts__Channels__Ntfy__Topic: <topic>
```

Then `docker compose up -d` to apply it.

Anything you change on the Alerts page is saved in the hub's database and wins over configuration;
a setting you have not changed there keeps following configuration, and **Reset to configuration**
forgets everything saved on the page. The webhook address and token, the ntfy topic and token, and
the Home Assistant webhook ID are secrets: the page only ever says "set", "set in configuration" or
"not set", they are stored encrypted with the hub's data-protection key, and they are never logged,
nor are the addresses alerts are posted to. That key is kept in `keys/` inside the hub's data
directory (`/data` in the container, which is the `devdash-data` volume), so the secrets stay
readable across `docker compose pull && docker compose up -d`. If you ever move the database without
that folder, the saved secrets cannot be read any more: the hub says so in its log and you enter them
again. A full Home
Assistant webhook address (`…/api/webhook/<id>`) pasted into the address box is split, so the ID is
kept with the secrets.

