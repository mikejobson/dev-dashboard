# Overview, history and finding things

The Overview page is where you start: what needs attention today, what changed since yesterday,
what you were last working on, what is running, and a heatmap of your commits. This page covers the
parts of it that need explaining, and the pages behind them.

## Activity

The Overview page has a calendar heatmap of your commits over the last year, and each repo's page a
small one. Hover a square for "12 commits on 3 Nov"; **By month** under it is the same data as a table.

The agent sends a count per day and nothing else: one
`git log --since=1.year --exclude=refs/stash --all --format=%ad%x1f%ae --date=short` per repo, run
again only when a ref moves or the day changes.

- **The day is the author date**, in the author's time zone: the day the work was done, which a rebase
  or a cherry-pick does not change.
- **Every branch counts**, remote-tracking branches and tags included. Stashes do not.
- **Mine or everyone's.** The agent compares each commit's author email with that repo's
  `git config user.email` and sends a second count for the ones that match. The email never leaves the
  machine. The Overview heatmap shows yours by default, with a switch to everyone's; a clone with no
  `user.email` cannot tell and is left out of "mine".
- **Counted once across machines.** The hub has counts, not commit IDs, so for each repo and day it
  takes the highest count any machine reports, and then adds the repos up. Clones share their history,
  so a commit that three machines have is one commit. The cost: if two machines each have commits of
  the same repo, on the same day, that the other has not fetched, that day shows the larger number,
  not the sum.

`"Agent": { "Activity": false }` turns it off on a machine.

## Command palette

**⌘K** (Ctrl+K on Windows and Linux) opens a command palette from any page; the search button at the
top of the navigation does the same. Type to find repos (by name, owner or branch), pull requests,
machines and pages, then **↑ ↓** to move, **Enter** to open, **Esc** to close. A match at the start
of a name comes before one at the start of a later word, which comes before one in the middle, and
things you opened recently are nudged up. With nothing typed it lists what you used last (remembered
in your browser), the pages, and these actions:

| Action | What choosing it does |
|---|---|
| **Refresh \<repo\> on \<machine\>** | asks that agent to rescan now, like the page's own [Refresh](repos.md#refresh-one-project) button, and opens the repo |
| **Fetch all** | the same for every repo that has a remote, on every machine that takes refreshes (the 60 most recently active, if there are more) |
| **Remove N safe projects…** | opens the Safety page with its confirmation dialog showing; nothing is removed unless you confirm there |
| **Update all agents…** | opens the Machines page with its Update dialog showing; nothing is queued unless you confirm there |

Nothing destructive ever runs from the palette itself. The only things it does directly are
refreshes and Open in T3 (which only opens a window), and the pages do not ask you to confirm
those either.

## Where I left off

**Left off** (in the navigation, ⌘K "Where I left off", and a compact card on the Overview) lists the
repositories you touched most recently, on any machine, one row per repo for its most recently touched
working tree. "Touched" is the newest of the last commit, the newest change to a tracked or untracked
file, and the T3 threads on it; checking out or pulling does not count as an edit, though a pulled
commit is still the branch's last commit. Each row shows the machine, branch, last commit, uncommitted
and untracked counts, up to five recently changed file names (names only, never contents), stashes,
unpushed commits, the branch's open pull request with its CI state, T3 threads, and your tags and
note, with Open in T3, a copyable `cd`, GitHub and Details.

The window is the last 14 days (`?days=` 1 to 90), grouped Today, Yesterday, This week and Earlier in
the hub's time zone (`TZ`). Pinned repos come first, whenever they were last touched. The agent sends
the recent file names from 0.8.0; older agents show the rest.

## Tags, notes and pins

On a repo's page, **Pin** and **Edit tags and note** keep your own words about a repository: up to 12
tags (lower case, `#` optional) and a one-line note of up to 200 characters. They live in the hub's
database and never reach an agent. Tags show on Local (with a tag filter, and `#tag` in its search
box; pinned rows first), on Left off, and in ⌘K, where typing `#client` lists the repos tagged
`client`. MCP's `list_projects` and `get_project` include them.

A **quiet tag** silences a repository: no at-risk, diverged, CI or T3 alerts for it, and Left off
hides it unless you ask. The default quiet tag is `archived`; set others with `Hub:Tags:QuietTags`
(commas or spaces).

## History

The hub keeps a small daily summary of each machine and working tree (never whole snapshots): sizes,
build output, uncommitted and unpushed work, and how much is at risk, for 180 days. Measured, 50
working trees on 3 machines for 180 days take about 3.3 MB.

- **Since yesterday** on the Overview: what became at risk, new unpushed commits, what was pushed or
  is no longer at risk, sizes that changed by at least 100 MB and 10%, and clones that appeared or
  went. It shows from the second day on.
- **History** (in the navigation and ⌘K): disk used by repos, work at risk, unpushed commits and build
  output, one line per machine over 30, 90 or 180 days, each chart with the same numbers as a table,
  and the working trees that grew most.
- A repo page's **Trends** table: size and unpushed commits per working tree over 30 days.
- The **at-risk alert** says how long ("Unpushed for 7 days"), and can wait until work has been at risk
  for a number of days in a row: `Hub:Alerts:Triggers:AtRisk:ForDays`, or on the Alerts page.
- MCP's `history` tool gives the same numbers per day.

A day is the hub's calendar day (`TZ`). A machine that did not report on a day has no point for it.
Settings under `Hub:History`: `Enabled` (`true`), `RetentionDays` (180).
