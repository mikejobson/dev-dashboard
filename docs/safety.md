# Safety, removing and archiving projects

## Safety

The Safety page answers two questions for every working tree on every machine: is anything here the
only copy, and could this folder be deleted without losing anything?

**At risk** lists work that exists only on that machine, with what it is and how long it has been
there: "2 commits on feature/x not on any remote, oldest 4 days". That covers commits on no remote,
branches that were never pushed (unless a remote branch already contains them, as after a merge and a
deleted remote branch), uncommitted changes, untracked files, stashes, tags that are not on the
remote, a detached HEAD on no branch, a submodule with unpushed or uncommitted work, and a repo with
no remote at all. Group it by machine or by repo; sort it oldest first or most severe first. The
number beside Safety in the navigation counts repos with commits on no remote.

**Safe to remove** lists working trees that are completely clean: nothing uncommitted or untracked,
no stashes, every branch contained in a remote branch, no local-only tags, no linked worktrees,
submodules clean and pushed, a remote, and no ignored files other than build output. It shows what
deleting each folder frees and the total, longest untouched first. A clone that is clean apart from
ignored files that are not build output (a `.env`, a local database) is **safe with caveats**: the
names are listed, because deleting the folder deletes them too. Each row has a **Remove** button, and
**Remove N safe projects** takes every plainly safe one at once: see
[Removing a project](#removing-a-project-and-cloning-it-back).

Everything else is folded away under **not sure**: nothing is known to be lost, but something is
missing or in the way. A machine whose agent is older than 0.6.0 does not report tags, ignored files
or submodules, so nothing on it is ever called safe; a machine that does not fetch never compares its
tags with the remote; and a repo that linked worktrees hang off cannot go before they do. The repo
page shows the same verdict as a badge beside each device.

What counts as build output is the list the size scan already uses (`node_modules`, `bin`/`obj` next
to a project file, `.venv`, `target`, `dist`, `.next`, and the framework caches `.angular`, `.nuxt`,
`.svelte-kit`, `.astro`, `.dart_tool`) plus tool caches and OS noise (`__pycache__`, `.pytest_cache`,
`.nyc_output`, `.vs`, `.DS_Store` and the like). Three more are recognised next to what makes them,
so they are not listed as files worth keeping, but they are never counted as reclaimable or offered
for cleaning because their names are too ordinary: NuGet's `packages` (with a `.sln` or
`packages.config` beside it or in the repo root), `test-results` and `playwright-report` (beside a
`package.json`), and `coverage`. Editor and assistant settings (`.idea`, `.vscode`, `.claude`) and
`.env` are not on any list.

**Linked worktrees** are listed under their main repo on every page, not as projects of their own,
and one that looks finished with (branch merged or deleted upstream, or idle for 30 days) is flagged.
Removing a worktree keeps its branches in the main repo, so a worktree is judged on its own folder
and the main working tree answers for the branches, stashes and tags.

### Removing a project, and cloning it back

On a machine with [agent actions](actions.md#running-a-fix-from-the-dashboard-agent-actions) on (and an agent on
0.6.0 or newer), **Remove** moves a project that is safe to remove **to that machine's trash**. It is
never deleted: the macOS Trash, the Windows Recycle Bin, or the freedesktop trash on Linux
(`~/.local/share/Trash`, with a `.trashinfo` so your desktop can restore it). If the folder cannot be
moved to the trash, the removal fails and the folder stays; there is no fallback to deleting.

On Windows the shell deletes a folder for good when it cannot recycle it, and with no one there to
answer its question it does so without asking. So the agent refuses, before anything is moved, when
the Recycle Bin is switched off for a drive, when the folder is bigger than the bin, and (0.9.0) when
any path in it is too long for the bin: a deep `node_modules` is the usual case. Delete the build
output first, or set a `TrashDirectory` (below), which takes a folder of any depth.

On macOS the agent asks the system's own `/usr/bin/trash` first (it ships with recent macOS), so the
folder shows up in the Trash with Finder's **Put Back**. On a Mac without that tool, or if it fails
and the folder is still where it was, the agent renames the folder into `~/.Trash` itself: it is in
the Trash and can be dragged out, but Finder offers no Put Back for it. Either way the agent checks
that the folder has really left its path before it reports the removal as done.

The dialog shows why the project is safe, what it frees, and, for a project that is safe with
caveats, a tick box per ignored file: nothing is queued until each is ticked. **Remove N safe
projects** lists every project and the total first, then queues one removal per project; projects
with caveats are left out of it and removed one at a time.

The page can be minutes old by the time you click, so the agent does not take its word:

1. the folder must be a repository inside the agent's scan roots, and actions must be on;
2. it runs `git fetch --all --prune`, and refuses if that fails;
3. it scans the folder again and judges it with the same rules as the page;
4. it refuses unless that verdict is safe, or safe with caveats and every caveat it finds was ticked;
5. it refuses if anything differs from what you were shown (the page sends a fingerprint of the
   facts: head commit, branches, reasons), with the reason.

Only then does the folder move. A **linked worktree** is not moved to the trash: it is removed with
`git worktree remove` (no `--force`), which deletes the folder and keeps its branch in the main repo.
The dialog says so.

Each removal is recorded: machine, path, remotes, default branch, size, who and when. **Removed**
on the Safety page and **Removed projects** on the Machines page list them, each with **Re-clone**,
which runs `git clone` into the same folder. A clone is only accepted into a folder that does not
exist, inside a scan root, from a URL that project had as a remote. The hub checks that against its
record, and the agent against its own: it only clones a URL it recorded when it removed that folder,
or one a repository it scans already uses. So the hub cannot make an agent clone an arbitrary URL.
A project that comes back (re-cloned, or dragged out of the trash) leaves the list; **Forget** drops
an entry without touching anything on the machine, after asking. For an archived project the entry is
the hub's only record of the archive, so forgetting it also drops its **Restore** button; the dialog
says where the archive file is, and it stays there.

To send removed projects somewhere other than the system trash, set
`"Agent": { "Actions": { "TrashDirectory": "/path/on/the/same/volume" } }`. A removal is a rename,
never a copy, so it has to be on the same volume as the projects.

## Archiving a project

For a project you are done with but that holds work nowhere else (or that you just want to keep), set
an archive folder on that machine, a local folder or a mounted NAS share:
`"Agent": { "Archive": { "Folder": "/Volumes/nas/archive" } }`. The agent never creates the folder,
so a share that is not mounted is reported, not filled in on the local disk. The Safety page and
the repo page then show **Archive** beside each project on that machine, at risk or not. Archiving
and restoring are [agent actions](actions.md#running-a-fix-from-the-dashboard-agent-actions): they need
actions on for that machine and an agent on 0.8.0 or newer.

Archiving does the same re-check as a removal (fetch, scan, fingerprint), checks there is room, and
writes `<name>-<yyyyMMdd-HHmmss>.tar.gz` (`.zip` on Windows) with everything in the folder: `.git`,
uncommitted, untracked and ignored files. Regenerable build output (`node_modules`, `bin`/`obj`,
`.venv`…) is left out unless you tick the box. Symbolic links are stored as links and never
followed. The agent reads the archive back and checks every entry, checks nothing in the folder
changed meanwhile, writes `<name>-<stamp>.json` beside it (SHA-256, file count, remotes, branches,
HEAD), and only then moves the folder to the trash. If a step before the manifest fails, the archive
is deleted and the folder is left alone. If only the last step fails (the folder cannot be moved to
the trash), the checked archive is kept (0.9.0): the action is reported as failed, "archived, folder not
removed", the archive appears in the Removed list beside the folder, which is still where it was, and
you can remove the folder yourself once you have looked at it. (A hub older than 0.9.0 does not list
such an archive; the action's output still names it.) Sockets, named pipes and devices in the folder
(git's fsmonitor socket, a dev server's) are not content: they are left out and listed as skipped in
the manifest. The Removed list has **Restore**, which unpacks an archive, after checking
the checksum, into the old folder or any free folder in a scan root.

`Agent:Archive:TimeoutMinutes` (180) bounds one archive or restore; `Hub:Actions:ArchiveLeaseMinutes`
(240) is how long the hub waits for its result. See [PLAN.md](../PLAN.md) §23 for the details and the reasoning.
