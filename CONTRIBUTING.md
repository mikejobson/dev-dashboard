# Contributing

Thanks for your interest in DevDash. It is a small project with one maintainer, so a short note first
saves everyone time.

## Before you start

- **Bugs:** open an issue with the bug template. Say which versions (the hub's is on every page of
  page, an agent's is `devdash-agent --version`), which OS, and what you saw.
- **Ideas and larger changes:** open an issue to talk about it before writing code, so we agree on
  the approach. [PLAN.md](PLAN.md) is the design record and explains why things are the way they are.
- **Security problems:** not in an issue, please. See [SECURITY.md](SECURITY.md).

## Making a change

How to build, run and test from source is in [docs/development.md](docs/development.md). In short:

```sh
dotnet build
dotnet test
```

- Keep a pull request to one change, and add or update tests for it. Tests run on Linux, macOS and
  Windows in CI; tests that touch dates should use the injected `TimeProvider`, not the clock.
- The agent must stay read-only by default. Anything that changes a repository or a machine is a
  typed action (`src/DevDash.Contracts/Actions.cs`), off unless that machine turns actions on, and
  checked again by the agent before it runs.
- Update the user documentation (`README.md`, `docs/`) when behaviour changes, and add a line to the
  `## Unreleased` section of [CHANGELOG.md](CHANGELOG.md) saying what changed for someone running
  DevDash.
- For design changes, add or update the section in PLAN.md.
- Never put real host names, tailnet names, email addresses, keys or tokens in code, tests, docs or
  screenshots. Use placeholders such as `devdash.your-tailnet.ts.net` and `example.com`.
- GitHub Actions are pinned to a commit SHA with the version in a comment; keep them that way.

By contributing you agree that your contribution is licensed under the project's [MIT licence](LICENSE).
