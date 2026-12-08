# Security

DevDash runs with access to your code folders, your git credentials and, with actions on, the power to
change things on your machines, so security reports are very welcome.

## Reporting a problem

Please report it privately, through GitHub's private vulnerability reporting:
[**Report a vulnerability**](https://github.com/mikejobson/dev-dashboard/security/advisories/new)
(the repository's **Security** tab, then **Report a vulnerability**). Only the maintainer sees it.

Please do not open a public issue, pull request or discussion for a security problem.

A useful report says what an attacker needs (a device on the tailnet, an agent key, a repository
cloned on a scanned machine, a GitHub issue…), what they can then do, and the version (hub and agent)
you found it in. Leave out your own tailnet names, keys and tokens.

## What to expect

This is a small project maintained in spare time. You should get an answer within a week. Fixes go
into a new release, and the release notes in [CHANGELOG.md](CHANGELOG.md) say what was fixed once a
release is out; you are credited unless you ask not to be.

## Supported versions

Only the latest release. Agents update themselves (see [docs/agent.md](docs/agent.md#updating-the-agent)),
and the hub is updated with `docker compose pull && docker compose up -d`.

## The design, in brief

[PLAN.md](PLAN.md) records the security model: §8 (security), §11 (agent actions), §12 (signed
updates), §18 (T3 threads and the label trigger) and §24 (the 0.8.2 security review). In short: the hub
is reachable only through `tailscale serve` on your tailnet; agents never accept connections, and run
only typed, allowlisted actions that their own machine has turned on; releases are signed and agents
refuse anything else.
