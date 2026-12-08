# Developing DevDash

How to build, run and test DevDash from source. [CONTRIBUTING.md](../CONTRIBUTING.md) says how to
propose a change, and [releasing.md](releasing.md) how a release is made.

## Run it locally

You need the .NET SDK (10 or newer), `git`, and the `gh` CLI logged in (or a `GITHUB_TOKEN`).

```sh
dotnet build
dotnet test

# 1. Start the hub: http://localhost:5210
dotnet run --project src/DevDash.Hub

# 2. In another terminal, run the agent against ~/Developer
KEY="$PWD/src/DevDash.Hub/devdash-data/dev-agent-key.txt"
dotnet run --project src/DevDash.Agent -- scan --api-key-file "$KEY"   # scan once and push
dotnet run --project src/DevDash.Agent -- run  --api-key-file "$KEY"   # keep scanning every 15 min
```

On first run the hub creates its SQLite database in `src/DevDash.Hub/devdash-data/`, issues one
agent API key, prints it once, and (in Development only) saves it to `dev-agent-key.txt` so the
agent can pick it up. More keys can be issued and revoked on the Machines page. Running from source,
the hub reads `src/DevDash.Hub/appsettings.json` (and `appsettings.Development.json`), so settings
can go there as well as in environment variables.

## Tests

`dotnet test` runs everything: parser fixtures, cleanup rules, scanner tests on throwaway git
repositories (with your own git config kept out of them), installer tests, and hub integration tests
on an in-memory database. CI runs them on Linux, macOS and Windows, with the Linux run in a time zone
14 hours ahead of UTC to catch tests that confuse local and UTC days.

Other checks CI makes, which you can run yourself:

```sh
shellcheck scripts/*.sh
scripts/release-signing-key.sh check          # the release public key is the same in all three places
scripts/test-ota.sh                           # the agent's self-update, end to end (see releasing.md)
docker build -t devdash-hub:dev . && scripts/smoke-test-hub.sh devdash-hub:dev   # the image starts and serves
```

`scripts/smoke-test-hub.sh` starts the image under a name of its own with a new data volume,
publishes no ports, and removes both when it is done.

## Layout

```
src/DevDash.Contracts   snapshot DTOs shared by agent and hub
src/DevDash.Core        git output parsers, remote URL normalisation, cleanup rules, safety analysis,
                        toolchain pins and global.json roll-forward (Toolchains/) (pure)
src/DevDash.Agent       devdash-agent: scanner, worker service, CLI, service installers, self-update (Updates/),
                        toolchains (Toolchains/), dependency checks (Dependencies/)
src/DevDash.Hub         ingest API, GitHub poller, alerts (Alerts/), Blazor UI, SQLite; wwwroot/palette.js is the
                        command palette's keyboard handling
tests/                  parser fixtures, rule tests, scanner tests on throwaway repos, hub integration tests
scripts/                install.sh and install.ps1 (agent installers), publish-agent.sh (release builds),
                        release-signing-key.sh (the release key), test-ota.sh (self-update, end to end),
                        smoke-test-hub.sh (the hub image starts), changelog-section.sh (release notes)
.github/workflows/      ci.yml (build, test and self-update on Linux, macOS, Windows; the hub image), release.yml (tag to signed release)
docs/                   user documentation; PLAN.md is the design record
```
