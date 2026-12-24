#!/usr/bin/env bash
# Prints the CHANGELOG.md section of one version: scripts/release-notes.sh 1.1.0
# Fails when there is none, so a release cannot go out without its change log.
set -euo pipefail
version=${1:?usage: $0 <version>}
notes=$(awk -v v="$version" '/^## \[/ { on = index($0, "## [" v "]") == 1; next } on' "$(dirname "$0")/../CHANGELOG.md")
[ -n "$(echo "$notes" | tr -d '[:space:]')" ] || { echo "CHANGELOG.md has no section for $version" >&2; exit 1; }
echo "$notes"
