# Cleanup and agent actions

## Cleanup

The Cleanup page lists findings from the rules in `src/DevDash.Core/Cleanup/Rules`. Each finding has
a short list of commands, each with a label and a Copy button: the ones that only look come first
(`git log`, `git stash show -p`, `git status` in a worktree), then the ones that fix. A branch that is
behind its upstream as well as ahead gets a rebase before its push, not a push that would be
rejected. Small `cd` and `code` chips copy a shortcut to the folder.

Each group also has a **Copy the fixes as a script** button per machine. It copies that machine's
fix commands for the group, with a comment line per finding. A script never mixes machines.

Snooze and dismiss decisions are stored against the finding's fingerprint, so they survive rescans.

One rule is about secrets: untracked files named like one (`.env*`, `*.pem`, `*.key`, `*.p12`, `*.pfx`,
`id_rsa*` and the other SSH key names, `credentials*.json`) that `.gitignore` does not cover, so a
`git add .` would commit them. It goes by the file name alone and suggests the lines to add to
`.gitignore`. Templates such as `.env.example` and public keys (`*.pub`) are left alone.

### Running a fix from the dashboard (agent actions)

By default DevDash only shows commands. A machine can opt in to running the safe ones. On that
machine:

```sh
devdash-agent install --enable-actions
```

That saves `"Agent": { "Actions": { "Enabled": true } }` in `~/.config/devdash/agent.json` and restarts
the service; nothing else in the configuration changes. (Editing `agent.json` and running
`devdash-agent restart` does the same. `devdash-agent run --enable-actions` is for a one-off agent in
a terminal: it starts a second agent beside the installed one and the setting lasts only while it
runs.) To turn actions off again: `devdash-agent install --set Actions:Enabled=false`.

That machine then gets a **Run on \<machine\>** button beside the fixes that have an allowlisted
action. Clicking it shows the machine, the repo and the exact git command, and nothing is queued until
you confirm. The agent picks it up at once (see [how a click reaches the agent](repos.md#refresh-one-project)), runs it, reports the result
and rescans, so the finding goes away. The Machines page lists every action: who queued it, when it
was claimed, and what git printed.

What keeps this safe:

- **Off by default, per machine.** Only the machine's own configuration turns it on. The hub shows
  Run buttons only for machines that report it, and `Hub:Actions:Enabled=false` turns it off everywhere.
- **Typed actions, not commands.** The hub sends a kind and its fields; the agent builds the
  arguments itself and runs them without a shell. The whole list (`src/DevDash.Contracts/Actions.cs`):

  | Action | What the agent does |
  |---|---|
  | Delete branches | `git branch -d` (never `-D`): git refuses a branch that is not merged |
  | Remove a worktree | `git worktree remove` (never `--force`), only inside the scan roots |
  | Prune worktrees | `git worktree prune` |
  | Fetch | `git fetch --prune` |
  | Push | `git push` of one branch to the same name, never forced; it fetches first and refuses if the branch is behind |
  | Pull | a fast-forward only (0.6.0) |
  | Drop a stash | `git stash drop`, only if the stash is still the commit you were shown. This deletes the stash. |
  | Clean build output | deletes build-output folders inside one repo for good (0.6.0); see [Build output](repos.md#build-output) |
  | Remove a project | moves a safe project to the trash, never deletes it (0.6.0); see [Removing a project](safety.md#removing-a-project-and-cloning-it-back) |
  | Clone | `git clone` back into a removed project's folder (0.6.0), or a repo another machine has into a new folder ("Clone here", 0.9.0), from a URL the agent already knows or, for Clone here, from a host and owner it already has a repo from |
  | Archive a project, restore an archive | packs a project into a verified archive, then moves it to the trash; unpacks one back (0.8.0); see [Archiving](safety.md#archiving-a-project) |
  | Clean a cache | runs that cache's fixed recipe, such as `dotnet nuget locals global-packages --clear`, `npm cache clean --force` or `docker image prune -f`, which delete cached files for good (0.8.0); see [Disk](machines.md#disk) |
  | Stop a dev server | SIGTERM to one listening process in a scanned repo, never SIGKILL (0.8.0); see [Dev servers](machines.md#dev-servers) |
  | Open in T3, start a T3 thread | opens the repo in T3 Code; starts a thread in a new worktree on a new branch (0.7.0). Starting a thread also needs `Agent:T3:AllowStartFromHub`, off by default; see [T3 Code](github-and-t3.md#t3-code-and-github-issues) |

  There is no rebase, reset, merge commit or force-delete. What is deleted for good is build output,
  a stash you chose to drop, and a cache you chose to clean, each confirmed with exactly what will run.
  Two more requests need no `--enable-actions`, because they change no repository: **Refresh** (a
  rescan, see [Refresh one project](repos.md#refresh-one-project)) and **Update** (governed by the
  agent's own update mode, see [Updating the agent](agent.md#updating-the-agent)).
- **Only what the agent says it knows.** An agent reports which kinds it takes. An older agent is
  never sent a newer kind; its buttons are disabled with "update the agent" as the reason.
- **Checked again on the machine.** The repo must be the top of a git working tree inside the agent's
  scan roots. Branch names go through `git check-ref-format` and must exist; a worktree must be a
  linked, unlocked worktree of that repo, on a branch. Git runs with an argument list, no shell.
- **Bound, once, and short-lived.** An agent only receives actions for the machine its key is bound
  to. Each action is handed out once and never retried, and expires if not picked up in 10 minutes.
- **Not cut off part-way (0.9.0).** Git killed in the middle of a write can leave a half-updated working
  tree, a half-removed worktree or a stale `index.lock`. So the local commands that change a repository
  (a fast-forward, `worktree remove`, `branch -d`, `worktree prune`, `stash drop`) get
  `Agent:Actions:WriteTimeoutSeconds` (900) instead of the 30-second read timeout, and when the agent is
  stopped while one runs it waits up to 15 seconds for it to finish. If one still has to be stopped,
  macOS and Linux send it SIGTERM first, so git removes its lock files, and the result names any
  `index.lock` left behind: check the repo with `git status`, then delete that file. (On Linux, systemd
  sends SIGTERM to git along with the agent when the service is stopped; on Windows, stopping the
  scheduled task ends the agent at once. Neither leaves any room for the wait.)

### Clone here and Bring up to date

Two buttons on the Local page (see [Across machines](repos.md#across-machines)) are built from the
actions above, with nothing new on the wire.

**Clone here** queues one Clone. Before queueing, the hub checks that the URL is a remote another
machine reports now for that hosted repo, that the target machine has no copy of the repo, that it
reports nothing at the folder, and that the folder is inside one of its scan roots. A clone back into
a removed project's folder keeps its own rules ([Removing a project](safety.md#removing-a-project-and-cloning-it-back)).
The agent then checks the folder itself (it must not exist, must be where it scans, and its parent
must not be a repository) and clones only from a URL it knows. Agents up to 0.8.x know a URL only if
one of their own repositories uses it or they removed a project with it from that folder, so the hub
never sends them one they would refuse: the button is disabled with "update the agent".

From 0.9.0 the agent also takes a URL it does not have, when it comes from a **host and owner it
already has a repo from**: the same `github.com/acme`, the same Azure DevOps project, the same GitLab
group in full. The URL must be https or ssh (the `git@host:path` form included), never plain http or
`git://`. So a machine that works on one repo of an organisation can be given its others from the
dashboard, and nothing else: the first repo of a new owner is cloned by hand. The hub applies the same
rule before it queues, and says which owner is missing. There is no extra switch; it follows
`Agent:Actions:Enabled`.

**Bring up to date** queues the same fast-forward pull each repo's own Pull button queues, one action
per ticked repo, each checked by the hub as if it were clicked alone and recorded with who asked. It
offers only what the Pull button would offer enabled (upstream of the same name, behind and not
ahead, a clean working tree), and never a repo whose last scan failed, one mid-merge or rebase, one
with a stale `index.lock`, or anything on an offline machine. The agent fetches and checks each again
before it runs `git merge --ff-only`. Since 0.8.4 an agent takes one action at a time, so the pulls run
one after another: the dialog shows which is running, which is next and how many wait, then each
repo's result (done, failed with git's message, or not queued with the reason). Each claim pushes back
the expiry of the pulls still waiting, so a long list does not time out behind a slow one.
