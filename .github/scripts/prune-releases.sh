#!/usr/bin/env bash
# Deletes old GitHub releases (keeping their tags), but never the newest one or one
# a project still pins: a kscript.json "kscript" version here, or in each extra
# repository named after the first argument. A site pinned to a deleted release
# can't install it, so move the pins (site/kscript.json, orimovo's site) first.
#
#   .github/scripts/prune-releases.sh orimovo/kscript orimovo/orimovo
#   DRY_RUN=1 .github/scripts/prune-releases.sh orimovo/kscript   # only says what it would delete
#
# Each release's notes should be in .github/release-notes/history.json before it goes.
set -euo pipefail
repo="${1:?usage: prune-releases.sh owner/repo [other/repo ...]}"
shift

keep=$(git ls-files '*kscript.json' | xargs -r grep -ho '"kscript": *"[0-9][^"]*"' | grep -o '[0-9][^"]*' || true)
for other in "$@"; do
  for path in $(gh api "repos/$other/git/trees/HEAD?recursive=1" --jq '.tree[].path | select(endswith("kscript.json"))'); do
    keep+=$'\n'$(gh api "repos/$other/contents/$path" --jq .content | base64 -d | grep -o '"kscript": *"[0-9][^"]*"' | grep -o '[0-9][^"]*' || true)
  done
done
latest=$(gh api "repos/$repo/releases/latest" --jq .tag_name)
history=$(jq -r '.[].tag' .github/release-notes/history.json)

for tag in $(gh api "repos/$repo/releases?per_page=100" --jq '.[].tag_name'); do
  if [ "$tag" = "$latest" ]; then echo "keep $tag (newest)"; continue; fi
  if grep -qx "${tag#v}" <<< "$keep"; then echo "keep $tag (pinned)"; continue; fi
  if ! grep -qx "$tag" <<< "$history"; then echo "keep $tag (notes not in history.json yet)"; continue; fi
  if [ -n "${DRY_RUN:-}" ]; then echo "would delete $tag"; continue; fi
  gh release delete "$tag" -R "$repo" --yes
  echo "deleted $tag"
done
