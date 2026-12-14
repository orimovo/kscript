#!/usr/bin/env bash
# Holds `merge-last` pull requests back until every other pull request has gone in (.github/workflows/merge-last.yml
# runs this whenever a pull request opens, closes, changes, or gains or loses a label, and every 30 minutes).
#
# A pull request labelled `merge-last`, and every release pull request (a release/... branch, which gets the label
# here), carries a `Merge last` commit status: pending while any other pull request is open, naming them, and passed
# once none is. The workflow can then finish a validated Cut release directly. Other held PRs use the queue.
#
# Every other open pull request counts, drafts and stacked ones too, except Mergify's own batch drafts
# (mergify/merge-queue/...), pull requests from bots, and ones labelled `do-not-merge` (parked: they aren't going in).
#
# Environment: GH_REPO, GH_TOKEN (writes statuses and labels), DRY_RUN=1 to only print.
set -euo pipefail

label='merge-last'
context='Merge last'
say() { printf '%s\n' "$*"; }
run() { if [ "${DRY_RUN:-}" = 1 ]; then say "would: $*" >&2; else "$@"; fi; }

# "number<TAB>head ref<TAB>head sha<TAB>author<TAB>labels (comma-separated)" of every open pull request.
open=$(
  gh api --paginate "repos/$GH_REPO/pulls?state=open&per_page=100" \
    --jq '.[] | "\(.number)\t\(.head.ref)\t\(.head.sha)\t\(.user.login)\t\([.labels[].name] | join(","))"'
)

release=false
held=()
others=()
while IFS=$'\t' read -r number ref sha author labels; do
  [ -n "$number" ] || continue
  case "$ref" in mergify/*) continue ;; esac
  case "$author" in *'[bot]') continue ;; esac
  case ",$labels," in *",do-not-merge,"*) continue ;; esac
  if [[ "$ref" == release/* || ",$labels," == *",$label,"* ]]; then
    if [[ ",$labels," != *",$label,"* ]]; then
      say "#$number is a release: labelling it $label"
      run gh api -X POST "repos/$GH_REPO/issues/$number/labels" -f "labels[]=$label" --silent
    fi
    if [[ "$ref" == release/v* ]]; then release=true; fi
    held+=("$number $sha")
  else
    others+=("#$number")
  fi
done <<< "$open"

if [ ${#others[@]} -eq 0 ]; then
  if [[ "$release" == true && -n "${GITHUB_OUTPUT:-}" && "${DRY_RUN:-}" != 1 ]]; then
    echo "release=true" >> "$GITHUB_OUTPUT"
  fi
  state=success
  description='No other pull request is open'
else
  state=pending
  description="Waiting for ${#others[@]}: ${others[*]}"
  # A status description holds 140 characters.
  [ ${#description} -le 140 ] || description="${description:0:137}..."
fi

for entry in "${held[@]}"; do
  number=${entry%% *}
  sha=${entry#* }
  say "#$number: $state ($description)"
  run gh api -X POST "repos/$GH_REPO/statuses/$sha" -f state="$state" -f context="$context" \
    -f description="$description" --silent
done
