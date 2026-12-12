#!/usr/bin/env bash
# Register chains rooted on the default branch and keep their branches up to date.
# The stack label lets Mergify auto-queue a member targeting another branch.
# A lower branch's new commits are merged upwards so every member includes its
# predecessor. GH_TOKEN makes each resulting push run that member's PR check.
#
# Environment: GH_REPO, PR (number), GH_TOKEN (writes pull requests, issues and stacks), DRY_RUN=1 to only print.
set -euo pipefail

label='stack'
api_version='X-GitHub-Api-Version: 2026-03-10'
say() { printf '%s\n' "$*"; }
run() { if [ "${DRY_RUN:-}" = 1 ]; then say "would: $*" >&2; else "$@"; fi; }

owner=${GH_REPO%%/*}
default=$(gh api "repos/$GH_REPO" --jq '.default_branch')

# "number<TAB>head<TAB>base" of the open pull request with this number.
pr_line() { gh api "repos/$GH_REPO/pulls/$1" --jq 'select(.state == "open") | "\(.number)\t\(.head.ref)\t\(.base.ref)"'; }
# The open pull requests from this repository whose head (or base) is the given branch.
by_head() { gh api "repos/$GH_REPO/pulls?state=open&head=$owner:$1&per_page=100" --jq '.[].number'; }
by_base() { gh api "repos/$GH_REPO/pulls?state=open&base=$1&per_page=100" --jq '.[].number'; }

start=$(pr_line "$PR")
if [ -z "$start" ]; then say "#$PR isn't open."; exit 0; fi

# Walk down to the bottom, then up to the top. A branch with more than one pull request on it isn't a chain: stop.
chain=("$start")
line=$start
while :; do
  base=$(cut -f3 <<< "$line")
  [ "$base" = "$default" ] && break
  below=$(by_head "$base")
  if [ "$(wc -w <<< "$below")" -ne 1 ]; then say "#$(cut -f1 <<< "$line") targets $base, which no single open pull request comes from."; break; fi
  line=$(pr_line "$below")
  chain=("$line" "${chain[@]}")
done
bottom_base=$(cut -f3 <<< "${chain[0]}")
line=$start
while :; do
  above=$(by_base "$(cut -f2 <<< "$line")")
  [ -z "$above" ] && break
  if [ "$(wc -w <<< "$above")" -ne 1 ]; then say "More than one pull request builds on #$(cut -f1 <<< "$line"): the stack stops there."; break; fi
  line=$(pr_line "$above")
  chain+=("$line")
done

numbers=()
for line in "${chain[@]}"; do
  numbers+=("$(cut -f1 <<< "$line")")
done

has_label() { gh api "repos/$GH_REPO/issues/$1/labels" --jq '.[].name' | grep -qx "$label"; }

if [ "${#numbers[@]}" -lt 2 ] || [ "$bottom_base" != "$default" ]; then
  say "#$PR isn't in a stack on $default."
  if has_label "$PR"; then run gh api -X DELETE "repos/$GH_REPO/issues/$PR/labels/$label" > /dev/null; say "Took the $label label off #$PR."; fi
  exit 0
fi
say "Stack, bottom first: ${numbers[*]/#/#}"

# The GitHub stack. An open stack holding the bottom one is this stack: add what it lacks on top. A member in
# another stack, or a stack whose order differs, is left for a person to sort out.
stacks=$(gh api -H "$api_version" "repos/$GH_REPO/stacks?per_page=100" \
  --jq '.[] | select(.open) | "\(.number)\t\([.pull_requests[] | select(.state == "open") | .number] | join(" "))"')
stack=''
known=()
while IFS=$'\t' read -r number members; do
  [ -z "$number" ] && continue
  for member in $members; do
    if [[ " ${numbers[*]} " == *" $member "* ]]; then stack=$number; read -ra known <<< "$members"; break 2; fi
  done
done <<< "$stacks"

if [ -z "$stack" ]; then
  say "Registering the stack."
  run gh api -X POST -H "$api_version" "repos/$GH_REPO/stacks" --input - > /dev/null \
    <<< "$(jq -nc --argjson p "[$(IFS=,; echo "${numbers[*]}")]" '{pull_requests: $p}')"
elif [ "${known[*]}" = "${numbers[*]:0:${#known[@]}}" ]; then
  missing=("${numbers[@]:${#known[@]}}")
  if [ "${#missing[@]}" -gt 0 ]; then
    say "Adding ${missing[*]/#/#} to stack $stack."
    run gh api -X POST -H "$api_version" "repos/$GH_REPO/stacks/$stack/add" --input - > /dev/null \
      <<< "$(jq -nc --argjson p "[$(IFS=,; echo "${missing[*]}")]" '{pull_requests: $p}')"
  else
    say "Already stack $stack."
  fi
else
  say "::warning::Stack $stack holds ${known[*]/#/#}, which isn't the bottom of this chain (${numbers[*]/#/#}): register it by hand."
  exit 0
fi

# Merge missing commits from each lower branch into the next one.
for ((i = 1; i < ${#chain[@]}; i++)); do
  lower=$(cut -f2 <<< "${chain[i-1]}")
  upper=$(cut -f2 <<< "${chain[i]}")
  behind=$(gh api "repos/$GH_REPO/compare/$upper...$lower" --jq '.ahead_by')
  [ "$behind" -eq 0 ] && continue
  say "#${numbers[i]} ($upper) lacks $behind commit(s) of $lower: merging them in."
  if [ "${DRY_RUN:-}" = 1 ]; then say "would: merge $lower into $upper" >&2; continue; fi
  if ! out=$(gh api -X POST "repos/$GH_REPO/merges" -f base="$upper" -f head="$lower" \
      -f commit_message="Merge $lower into $upper (restack)" --jq '.sha' 2>&1); then
    say "::warning::Couldn't merge $lower into $upper (#${numbers[i]}): $out. Merge it by hand."
    break
  fi
done

# Mark registered stack members for native auto-queue.
for number in "${numbers[@]}"; do
  if ! has_label "$number"; then run gh api -X POST "repos/$GH_REPO/issues/$number/labels" -f "labels[]=$label" > /dev/null; say "Labelled #$number $label."; fi
done
