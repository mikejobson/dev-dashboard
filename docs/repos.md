# Repositories: across machines, refresh, branch map and build output

## Across machines

The Local page has a column per machine and a row per repo. It answers "where is each repo out of
step, and can I fix it from here?"

**Filters.** Besides Dirty, Ahead, Behind, Stale and Not git there are two cross-machine filters:

- **Differs across machines** keeps repos whose copies on two or more machines are on different
  branches (a detached HEAD counts as its own), have the same branch checked out at different
  commits, or where one copy is behind its upstream and another is not. The row says what differs in
  words, for example "main is at different commits: 1a2b3c4 on studio-mac; 5d6e7f8 on travel-air" or
  "Behind its upstream on travel-air (3 commits on main); up to date on studio-mac". Linked worktrees
  are not compared: they are on another branch on purpose.
- **Only on one machine** keeps repos that one machine alone has, worth knowing before it is wiped
  or lost. The row says whether that copy is fully pushed, using the same verdict as the Safety page
  ("only on studio-mac, fully pushed", "not fully pushed" with the reasons in the tooltip, or "not
  sure it is pushed" when the agent did not send enough to tell). A repo with no remote is never
  fully pushed.

Every filter, the owner and tag, the sort and the search box are in the address (`?differs=1&q=api`),
so a view can be bookmarked and comes back after a reconnect.

**Offline machines.** A machine that has not reported for longer than `Hub:OnlineWindowMinutes` (35)
says so in its column header ("offline · seen 3d ago") and its column is muted. Its last report
still counts in the comparison, but every sentence it is in says how old it is ("old-mini (as of
3d ago, offline)"), and a difference that only that old copy makes is marked "may be out of date".
A repo whose latest scan failed is treated the same way. Nothing is offered on an offline machine.

**Clone here.** A blank cell means that machine does not have the repo. For a repo with a hosted
remote, on a machine whose agent takes actions, a **Clone here** button proposes cloning it from the
URL another machine uses into the machine's first scan root plus the repo's folder name. You can
change the folder in the dialog; it must be inside a folder the machine scans and nothing may be
there. See [Clone here](actions.md#clone-here-and-bring-up-to-date) for what the hub and the agent check.
The machine's agent takes the clone only from a host and owner it already has a repo from, so the
first repo of a new organisation on a machine is cloned by hand; the button says so when that is why
it is disabled. Agents up to 0.8.x clone only a URL one of their own repos already uses, so on those
the button is disabled and says to update the agent.

**Bring up to date.** Each machine's column header (on a phone, the list of machines above the table)
has **Bring up to date (N)**: every repo on that machine whose checked-out branch is behind its
upstream and can be fast-forwarded. The dialog lists them to untick and, folded away, the repos that
are behind but left out and why: uncommitted changes, diverged, no upstream or an upstream of another
name, a scan that could not read it, a merge or rebase in progress, a stale `index.lock`. See
[Clone here and Bring up to date](actions.md#clone-here-and-bring-up-to-date).

**Git in the middle of something.** From 0.9.0 agents, a working tree with a merge, rebase,
cherry-pick, revert, `git am` or bisect left in progress shows a chip ("merge in progress") on Local
and on the repo page, as does an `index.lock` that has been there at least ten minutes longer than
the scan that saw it ("stale index.lock"), which makes every git command that writes the index fail.

## Refresh one project

The agent rescans everything every 15 minutes, and a folder about 20 seconds after files in it change.
That misses what happens elsewhere: a push from another machine, a branch deleted on GitHub. For that,
the repo page has a **Refresh** button (every machine that has the repo, or one machine's row) and the
Local page has a small ⟳ on every entry. A click asks that machine's agent to rescan that one top-level
folder now, without waiting for the next full scan:

- it fetches, whatever the 4 hour interval says, but only if that machine has auto-fetch on;
- it measures the folder's size again, which is otherwise done once a day;
- it re-reads the git state, and the branch map follows if the fetch moved anything;
- then it pushes the snapshot and reports. The button shows "Refreshing on work-mac…", then
  "Refreshed 3 s ago" or what went wrong (a fetch that failed counts as wrong).

It is read-only apart from that fetch, so there is no confirmation dialog and it does **not** need
`--enable-actions`. What it does need is an agent on 0.5.0 or newer that listens for requests, which
is every agent unless both updates and actions are off. Where it is not available the button is greyed
out and its tooltip says why. The agent checks that the path is inside its scan roots before doing
anything, runs one scan at a time (a refresh waits for a full scan in progress), and treats several
requests for the same folder as one. Refreshes are not listed among the agent actions on the Machines
page; the last 100 are folded away under that list, so they cannot crowd out the record of a fix.

**How a click reaches the agent.** The hub never connects to an agent. The agent asks the hub for
work with `POST /api/v1/actions/claim?wait=25`, and when there is none the hub holds that request for
up to 25 seconds and answers the moment something is queued for that machine; the agent then asks
again straight away. A click therefore arrives in well under a second instead of on the next 30 second
poll, and that goes for Run and Update too. 25 seconds is under the idle timeout of `tailscale serve`
and most proxies; change it with `Agent:Actions:LongPollSeconds` (0 turns it off). If the hub answers
at once with nothing (a hub older than 0.5.0) or cannot be reached, the agent goes back to asking every
`Agent:Actions:PollSeconds` (30), backing off from 2 seconds after an error. An agent older than 0.5.0
sends no `wait` and is answered at once, as before.

## Branch map

A repo's page opens with a branch map: its commits drawn like `git log --graph`, for every device
that has the repo at once. It shows where each branch, checked-out HEAD (ringed), linked worktree,
stash and remote-tracking ref sits, with a colour per device. A commit that only one device has is
drawn in that device's colour, and a dot per device on every row says whether the commit is on a
local branch there, only fetched, or absent. Unpushed commits are hollow, uncommitted changes are a
dashed "ghost" commit on top of the HEAD they sit on, merged branches are dimmed (or hidden), and
open pull requests sit on their branch as a chip that links to GitHub (see
[GitHub on the branch map](github-and-t3.md#github-on-the-branch-map)). A branch that is at different commits on
two devices is called out above the map: "3 commits ahead" when one only has to catch up, "diverged"
when each has commits the other lacks. The number is git's own count when a device has one (its
branch against an upstream that is where the other device is); otherwise it is counted on the map
and reads "at least 3" when the map does not hold every commit in between. `origin/main` appears twice when one device fetched more
recently than another. Click a commit for its full sha, author and which devices have it; click a
device in the legend to take it out of the picture.

For this the agent sends a compact commit graph per repo (a handful of `git log` calls, cached
until a ref moves): up to 250 commits that are not on the default branch yet, the default branch's
newest 20, and the commits branches fork from. Long stretches of the default branch in between are
drawn as "… N commits". A branch that was merged is drawn under the merge that brought it in, even
when it got there through a chain of other pull requests: the agent sends the few commits in
between, or, when they are many, just where it joined, which the map draws as a dashed line.

In a git-flow repository (default branch `main`, work merged into a newer `develop`) the map is
drawn along `develop`, and "merged" on the map means merged into `develop`. **Hide merged branches**
takes those branches off the map together with the commits only they needed. The Cleanup page still
means merged into the default branch. Agents older than this feature send no graph: the map says which device
needs [updating](agent.md#updating-the-agent), and still places that device's branches where another device
knows the commit.

Above the map, and on each branch's row further down the page, a device that is plainly ahead of its
remote branch gets **Push \<branch\> from \<machine\>** and one that is plainly behind gets
**Pull \<branch\> on \<machine\>**. Both are [agent actions](actions.md#running-a-fix-from-the-dashboard-agent-actions):
confirmed first, and only on a machine that has them on. The pull is a fast-forward and nothing else.
The agent fetches; a checked-out branch is moved with `git merge --ff-only @{u}`, and only when its
working tree has no uncommitted changes (the button is disabled, and says so, when the last scan saw
some); any other branch is moved with `git fetch <remote> <branch>:<branch>`, which git refuses unless
it is a fast-forward. A branch that is both ahead and behind gets neither button.

## Build output

The repo page also lists each clone's **build output** folder by folder with a **Clean** button, and
**Clean all build output** per clone. Clean deletes the folder for good, not to the trash, since a
build or an install recreates it. The agent only deletes a folder that has a build-output name by
the size scan's own rule, that is really inside the repository with no link anywhere on the way, and
that `git ls-files` says holds nothing tracked. The Cleanup page's "build output" finding has the
same action as its **Run** button.
