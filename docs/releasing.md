# Releasing DevDash

For maintainers: how a release is made and signed.

## Making a release

1. On `main`, set the version in `Directory.Build.props` (`<Version>0.9.0</Version>`).
2. In `CHANGELOG.md`, rename the `## Unreleased` section to `## 0.9.0 (YYYY-MM-DD)`, check it says
   what changed for someone running DevDash, and start a new empty `## Unreleased` above it. The
   release's notes are this section, and the release fails without it.
3. Commit, push to `main`, and wait for CI to pass.
4. Tag that commit and push the tag:

```sh
git tag v0.9.0
git push origin v0.9.0
```

The [Release workflow](../.github/workflows/release.yml) then:

1. **checks the tag:** that it is `vMAJOR.MINOR.PATCH` (optionally with a pre-release suffix), that
   the signing key secret is set and matches the public key in the source, that `Directory.Build.props`
   has the same version, that `CHANGELOG.md` has a section for it, that the tagged commit is on
   `main`, and that CI passed for that commit (it waits up to 45 minutes for a CI run still going);
2. runs the tests on Linux, macOS and Windows;
3. publishes the agent for macOS (arm64, x64), Windows (x64, arm64) and Linux (x64, arm64) as
   `devdash-agent-<os>-<cpu>.tar.gz` or `.zip`, plus `version.txt`, `checksums.txt` and its signature
   `checksums.txt.sig`, and runs the macOS and Windows builds on real runners, checking the signature
   with the binaries just built;
4. builds the hub image, starts it and checks it serves (`scripts/smoke-test-hub.sh`), then pushes it
   for amd64 and arm64 to `ghcr.io/mikejobson/dev-dashboard-hub` **by digest only**, with no tag;
5. once all of that has passed: creates the GitHub Release as a draft with the agent files and the
   changelog section as its notes, tags the image `0.9.0`, `0.9` and `latest`, and publishes the
   release.

So if any check fails, nothing anyone installs has moved: `latest` still points at the previous
release, and there is no release for the install scripts or agents to find. A failure in the last job
can leave a draft release behind; delete it before running the workflow again.

The tag is the version: `devdash-agent --version` and the Machines page report it. A tag with a
suffix, such as `v0.9.0-rc.1`, becomes a pre-release, which the install scripts and `latest` skip;
`Directory.Build.props` then has the version without the suffix (`0.9.0`).
The first time, make the `dev-dashboard-hub` package public in the repository's Packages settings
so `docker compose up -d` can pull it without logging in.

`scripts/publish-agent.sh <version> [rid...]` builds the same archives locally into `dist/`, and
`scripts/changelog-section.sh <version>` prints the notes a release would get.

## Signing key

Every release is signed, and the workflow refuses to publish one that is not: it fails at its first
step if the `DEVDASH_RELEASE_SIGNING_KEY` secret is missing, or is not the private half of the
public key in the source.

Set it up once, before the first signed release:

```sh
scripts/release-signing-key.sh generate           # new ECDSA P-256 key pair
gh secret set DEVDASH_RELEASE_SIGNING_KEY < ~/devdash-release-signing-key.pem
git commit -am "Add the release public key" && git push
```

`generate` writes the private key to `~/devdash-release-signing-key.pem` (never into the repository)
and the public key into the three places that need it:
`src/DevDash.Agent/Updates/ReleaseSigning.cs`, `scripts/install.sh` and `scripts/install.ps1`. CI
checks that the three agree. Keep a copy of the private key somewhere safe and offline and delete it
from your machine. If it is lost, installed agents can never verify another release and each needs
one reinstall; if it leaks, whoever has it can sign a release your agents will accept, so generate a
new one, release, and reinstall the agents.

Tag only after the commit with the public key is on `main`: the install one-liner reads
`install.sh` from `main`, and from that commit on it refuses a release with no signature.

**Forks:** a fork's agents must trust the fork's key, not this repository's. Run the three commands
above in the fork, and set the fork as the source of releases: the default of
`Agent:Updates:Repository` in `src/DevDash.Agent/appsettings.json` and `UpdateOptions.cs`,
`DEVDASH_REPO` (or the default) in the install scripts, and `Hub:Updates:Repository` for the hub.

`scripts/test-ota.sh` runs the whole update for real on your machine, in a temporary folder with a
throwaway key: two builds, a signed release folder on localhost, install, update, roll back,
releases that must be refused, and a confirmation against a hub. CI runs it on Linux, macOS and
Windows. Test builds get their key from `-p:DevDashUpdatePublicKeyFile=<pem>` at compile time; there
is no way to change the trusted key at run time, and the release workflow rejects a binary built
that way.
