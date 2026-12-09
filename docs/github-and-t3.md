# GitHub and T3 Code

## GitHub

The hub polls GitHub every 5 minutes with read-only GraphQL queries. It writes only when you turn on
issue write-back (a comment and a label on issues it started threads for). It takes the token from
`GitHub:Token`, then `GITHUB_TOKEN`, then `gh auth token`. A fine-grained token with read-only
Metadata, Contents, Pull requests and Issues (Issues: write for write-back) is the least access it
needs; `gh auth token` works too but can write to every repo you can. All your orgs are discovered
automatically; list any to skip in `GitHub:ExcludeOrgs`. For the Docker image that is one environment
variable per org, in a `docker-compose.override.yml` (see [the hub](hub.md#configuration)):

```yaml
services:
  hub:
    environment:
      GitHub__ExcludeOrgs__0: some-org
      GitHub__ExcludeOrgs__1: another-org
```

When running from source, `src/DevDash.Hub/appsettings.json` works too.

### GitHub on the branch map

Open pull requests are drawn on a repo's [branch map](repos.md#branch-map), at the tip of their branch: a
chip with the CI state as a dot (green passing, amber running, red failing), the number and title, and
"draft", "in review", "approved" or "changes" for where the review stands. It links to the pull
request. The same chip sits beside the branch's name in the **Branches** table further down the page.

A pull request is matched to the repo by its GitHub identity, and to a branch in two ways: by commit,
when a branch is at the very commit the pull request is at on GitHub (so a local branch with another
name is found too, and it is the only way a pull request from a fork matches), and otherwise by name,
against the branch a local branch tracks. When the two disagree (you have commits you have not
pushed, or GitHub has some you have not fetched) the chip is marked **≠** and its tooltip says which
commit GitHub has. Pull requests whose branch is on none of your machines are listed under the map.

This uses what the poll already fetches (pull requests you opened, are assigned, or are asked to
review, with the `statusCheckRollup` of the head commit) plus the head commit's id, so it costs no
extra requests. Pull requests you are not involved in are not shown.

## T3 Code and GitHub issues

When a machine has [T3 Code](https://t3.codes), its agent (0.7.0 or newer) finds T3's command-line tool
(`~/.t3/bin/t3`; on Windows `t3.exe` or `t3.cmd` there, else on `PATH`; or `Agent:T3:Path`), scans
`~/.t3/projects` as well as `~/Developer` when no roots are configured, and reports each repository's
T3 threads: what they are called, whether they are running, waiting for you or settled, their branch and
any pull request they opened. Only a repository's **own** T3 project counts: a project that several
scanned repositories fall inside (one rooted at `~/Developer`, say) is shown for none of them. Worktrees
T3 makes for its threads (`~/.t3/worktrees/…`) are listed on the repository they belong to, marked
"T3 Code", and never offered for removal: archive the thread in T3 instead. `--no-t3` turns all of it off.
If T3 Code is not installed or not running, nothing is reported and the scan carries on. Each full scan
asks T3 for the threads of every repository; one T3 says is in no project is asked again only once an
hour (`Agent:T3:NoProjectRecheckMinutes`), so a repository you have just added to T3 can take up to an
hour to show its threads, or Refresh it.

With actions on for that machine (`devdash-agent install --enable-actions`), the repo page also has **Open in T3** (opens the project in the
T3 Code app on that machine; it only opens a window, so a click queues it without a dialog, as ⌘K always did) and **Ask Claude in T3**: a prompt, a machine, and a new branch
(`t3/<slug>`) to start a T3 thread on, in a new worktree based on the repo's default branch, so your
checked-out work is not touched. **Fix in T3** buttons start one with the prompt filled in, for a pull
request of yours with failing CI (with the failing run's address), vulnerable packages, and a pinned
toolchain a machine lacks. ⌘K offers "Open … in T3" and "Ask Claude in T3 about …".

Starting a thread sends a prompt that Claude then acts on with that machine's access, so each agent
must also allow it: `devdash-agent install --set T3:AllowStartFromHub=true` (from 0.8.2; off by
default, and Open in T3 does not need it). Until then the buttons are greyed out and say why when clicked or tapped, and
issue threads for that machine wait.

The **Issues** page lists the open issues of the GitHub repositories you have cloned (conditional
requests, so an unchanged list costs nothing), each with **Start in T3**: the issue, its labels and
its latest comments go into a prompt from a template you can edit, framed as untrusted text written by
the issue's author, asking for a fix on `issue/<n>-<slug>`, the tests run, and a pull request that says
"Fixes #<n>". An issue gets one thread; **Start again** starts another.

**Starting threads from a label** is off until you turn it on in the Issues page's settings, and then
only for the repos you tick. When an open issue gets the label (`t3` by default), a thread starts on the
repo's preferred machine, or the most recently seen one that can. Because a thread usually runs with
full access to its machine, the label is only trusted when it was added by an allowed GitHub login (by
default the user the hub's token belongs to, checked against the issue's events), and on a public
repository only when the issue was written by one too. Anything else waits on the page as "needs a
manual start", with the reason. Optionally, and off by default, the hub comments "Started a Claude
thread for this issue" (no links, no machine names) and/or swaps the label for `t3:started`; a token
that may not do that is reported on the page.
