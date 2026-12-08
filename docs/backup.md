# Backing up and restoring the hub

Everything the hub cannot rebuild lives in its data directory (`/data` in Docker, the `devdash-data` volume):

- `devdash.db`, the SQLite database: agent API keys and the machines they are bound to, MCP tokens, alert
  settings and their encrypted secrets, notes and tags, history, removed and archived projects, T3 threads.
- `keys/`, the data-protection keys. They decrypt the alert secrets saved on the Alerts page (and sign-in
  cookies). A database restored without its keys loses those secrets, so the two are always backed up together.

Snapshots from agents are not precious: every agent sends a fresh one within minutes.

## What the hub does by itself

Once a day the hub writes a backup into `backups/` in the data directory (`/data/backups` in Docker) and keeps
the newest seven. A backup is one zip file, `devdash-backup-<yyyyMMdd>-<HHmmss>.zip` (UTC time), holding:

| Entry | What it is |
| --- | --- |
| `devdash.db` | A whole, consistent copy of the database, written by SQLite's `VACUUM INTO`. It is safe to take while the hub runs and agents write; it never needs the write-ahead log. |
| `keys/*.xml` | The data-protection keys. |
| `backup.json` | When it was made, by which hub version, the database's schema version, and why (daily, or who asked). |

The first daily backup is made a couple of minutes after the hub starts, and then once per calendar day in the
hub's time zone (`TZ` in `docker-compose.yml`). A failed backup is tried again an hour later.

The same hourly pass also checkpoints SQLite's write-ahead log (`devdash.db-wal`), so it does not grow without
bound between restarts, and once a day removes rows that no longer affect anything (expired snoozes, old
dismissals of findings that are gone, records for issues that were closed long ago, removed-project records the
Removed projects list already hides).

### On the Machines page

**Machines → Hub backups** lists the backups with their sizes, says when the last one was made and how much space
is left on the hub's disk, and shows the error if the last one failed.

- **Back up now** makes one straight away (it counts towards the number kept).
- Click a file name to **download** it. The backups sit on the same disk as the hub, so download one now and then
  and keep it somewhere else; a lost disk or a deleted volume takes the backups with it.

### Alerts

Two alert triggers on the Alerts page watch this, both on by default:

- **Hub disk low**: less than 2 GB free on the disk that holds the data directory (change the amount there).
- **Hub backup failed**: the last backup failed, or none has succeeded for two days.

### Settings

Set these like any other hub setting (in Docker, under the hub's `environment:` in `docker-compose.yml`):

| Setting | Default | Meaning |
| --- | --- | --- |
| `Hub__Backup__Enabled` | `true` | Make the daily backup. When `false`, **Back up now** still works. |
| `Hub__Backup__Keep` | `7` | How many backup files to keep; older ones are deleted after each new backup. |
| `Hub__Backup__Directory` | `backups` in the data directory | Where backups go. Point it at another mounted volume to keep them off the data disk. |

The hub needs free space for about twice the database's size while it writes a backup.

## Restoring

The hub has a `restore` command. It works on a stopped hub, and changes nothing unless the backup is whole:

1. It unpacks the backup beside the data directory and runs SQLite's integrity check on the database.
2. It moves what is there now (`devdash.db`, `devdash.db-wal`, `devdash.db-shm` and `keys/`) into
   `before-restore-<yyyyMMdd-HHmmss>/` in the data directory. Nothing is deleted.
3. It puts the backup's database and keys in their place.

When the hub starts on the restored database it upgrades it if it came from an older version. It refuses to start
on a database written by a newer hub than itself; run that newer version, or restore an older backup.

### With Docker

From the folder with `docker-compose.yml`. Leave the `tailscale` container running: the hub shares its network.

```sh
docker compose stop hub

# The backup must be inside the data volume. Restoring one of the hub's own backups: skip this step.
# Restoring one you downloaded:
docker compose cp ./devdash-backup-20261208-030000.zip hub:/data/backups/

docker compose run --rm --no-deps hub restore /data/backups/devdash-backup-20261208-030000.zip
docker compose start hub
```

`restore` prints where the previous files went. Once the hub is running and looks right, you can remove that
folder:

```sh
docker compose run --rm --no-deps --entrypoint sh hub -c 'rm -r /data/before-restore-*'
```

### Without Docker

Stop the hub, then run the same command with the same `Hub__DataDirectory` the hub uses:

```sh
dotnet DevDash.Hub.dll restore /path/to/devdash-backup-20261208-030000.zip
```

From a checkout: `dotnet run --project src/DevDash.Hub -- restore /path/to/backup.zip`.

`restore` puts the database at `devdash.db` in the data directory, which is where the hub keeps it unless
`ConnectionStrings__DevDash` says otherwise.

Exit codes: `0` restored, `1` nothing was restored (the message says why), `64` wrong arguments.

### By hand

A backup is an ordinary zip, so with the hub stopped you can also do it yourself: move `devdash.db`,
`devdash.db-wal`, `devdash.db-shm` and `keys/` out of the data directory, then unzip the backup's `devdash.db` and
`keys/` into it. Never leave an old `devdash.db-wal` beside a restored `devdash.db`: SQLite would replay it into
the restored database.

### After restoring

- Agents keep their API keys: a key issued before the backup still works. Keys issued after it are gone; issue
  them again on the Machines page.
- Alert channel secrets saved on the Alerts page work again, because the keys came back with the database.
- Snapshots, GitHub data and issue lists refresh on their own within minutes.

## How the procedure was tested

`tests/DevDash.Hub.Tests/BackupTests.cs` backs up a hub that has an agent key and an encrypted alert secret,
restores the zip into an empty data directory with the `restore` command, starts a new hub on the result and checks
that the agent key still signs in (and only for its own machine) and that the secret still decrypts. Other tests
check that existing files are moved aside, that a backup with no database, a broken database or a key entry that
escapes `keys/` changes nothing, retention, the hourly retry after a failure, the download link, and the
write-ahead-log checkpoint on a database file.

The whole procedure was also run by hand on a hub started from source with a temporary data directory: the daily
backup appeared two minutes after start, `restore` over the live data directory moved the old files aside, and the
restarted hub accepted the agent key it had before and refused a wrong one.
