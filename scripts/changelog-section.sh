#!/bin/sh
# Prints one version's section of CHANGELOG.md, without its heading: the release notes for that version.
# Fails if CHANGELOG.md has no section for it, or the section is empty.
#
#   scripts/changelog-section.sh 0.8.3
#
# A section starts at a line "## <version>" (anything may follow, such as the date) and ends at the
# next "## " heading.
set -eu

version="${1:?usage: changelog-section.sh <version>}"
version="${version#v}"
changelog="${CHANGELOG:-$(dirname "$0")/../CHANGELOG.md}"

[ -f "$changelog" ] || { echo "changelog-section.sh: $changelog not found." >&2; exit 1; }

section="$(awk -v v="$version" '
  /^## / {
    if (inside) exit
    heading = substr($0, 4)
    split(heading, words, " ")
    if (words[1] == v) { inside = 1; next }
  }
  inside { print }
' "$changelog")"

# Trim blank lines at either end.
section="$(printf '%s\n' "$section" | awk 'NF { found = 1 } found' | awk '{ lines[NR] = $0 } NF { last = NR } END { for (i = 1; i <= last; i++) print lines[i] }')"

if [ -z "$section" ]; then
  echo "changelog-section.sh: CHANGELOG.md has no section \"## $version\" (or it is empty). Add one before tagging v$version." >&2
  exit 1
fi

printf '%s\n' "$section"
