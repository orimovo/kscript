#!/usr/bin/env bash
# Keeps stacked pull requests together in the merge queue (.github/workflows/stacks.yml runs this when a pull request
# opens, changes base, gets a new commit, or is marked ready or draft).
#
# A stack is pull requests that build on each other: each based on the branch of the one below it, the bottom one on
# master. Mergify treats them as one only once GitHub knows they are a stack, and only when the top one is queued:
# queuing it queues every one below it, none goes in until all of them pass their queue conditions, and they land
# together. Queued one by one (as leaving draft does), each goes in on its own. So, for the chain this pull request is
# part of:
#
# 1. Register it as a GitHub stack, or add the new ones to the stack its lower part already is.
# 2. Label every member `stack`. The auto-queue rule in .mergify.yml skips that label, so no member is queued alone.
# 3. Once no member is a draft any more, queue the top one with `@mergifyio queue`, which queues the whole stack.
# 4. Bring every member up to date with the one below it: when a lower branch gets a new commit, merge it into the
#    branch above (a merge commit, never a rebase), bottom first, so the change climbs the whole stack. Mergify won't
#    queue a member that lacks the newest commit of the one below (`stack-restacked`), and master moving is handled by
#    update-open-prs.yml, so this is the only thing that keeps a stack restacked.
#
# A pull request on its own (its lower ones merged, or it was taken off the stack) loses the label, so leaving draft
# queues it as usual.
#
# Each merge is pushed with GH_TOKEN, so the member's own PR check runs on it.
#
# Environment: GH_REPO, PR (number), GH_TOKEN (writes pull requests, issues and stacks), DRY_RUN=1 to only print.
set -euo pipefail

label='stack'
api_version='X-GitHub-Api-Version: 2026-03-10'
say() { printf '%s\n' "$*"; }
run() { if [ "${DRY_RUN:-}" = 1 ]; then say "would: $*" >&2; else "$@"; fi; }

owner=${GH_REPO%%/*}
default=$(gh api "repos/$GH_REPO" --jq '.default_branch')

# "number<TAB>head<TAB>base<TAB>draft" of the open pull request with this number.
pr_line() { gh api "repos/$GH_REPO/pulls/$1" --jq 'select(.state == "open") | "\(.number)\t\(.head.ref)\t\(.base.ref)\t\(.draft)"'; }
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
drafts=0
for line in "${chain[@]}"; do
  numbers+=("$(cut -f1 <<< "$line")")
  [ "$(cut -f4 <<< "$line")" = true ] && drafts=$((drafts + 1))
done
top=${numbers[-1]}

has_label() { gh api "repos/$GH_REPO/issues/$1/labels" --jq '.[].name' | grep -qx "$label"; }

if [ "${#numbers[@]}" -lt 2 ] || [ "$bottom_base" != "$default" ]; then
  say "#$PR isn't in a stack on $default."
  if has_label "$PR"; then run gh api -X DELETE "repos/$GH_REPO/issues/$PR/labels/$label" > /dev/null; say "Took the $label label off #$PR."; fi
  exit 0
fi
say "Stack, bottom first: ${numbers[*]/#/#}"

# 1. The GitHub stack. An open stack holding the bottom one is this stack: add what it lacks on top. A member in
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

# 4 first, so the queue below asks for what is current. A member whose branch lacks the head of the one below gets
# it merged in. A conflict is left for a person: a warning names it.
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

# 2. The label, so none is queued alone.
for number in "${numbers[@]}"; do
  if ! has_label "$number"; then run gh api -X POST "repos/$GH_REPO/issues/$number/labels" -f "labels[]=$label" > /dev/null; say "Labelled #$number $label."; fi
done

# 3. Queue the whole stack from its top once every member is ready. Mergify holds it until each passes its queue
# conditions (its PR check), so this can be said as soon as the last draft is marked ready.
if [ "$drafts" -gt 0 ]; then say "$drafts member(s) still draft: the stack is queued once all are ready."; exit 0; fi
# Once per push: a queue asked for after the top's newest commit still holds. After a fix is pushed (the stack was
# taken out of the queue), it is asked again.
pushed=$(gh api "repos/$GH_REPO/pulls/$top" --jq '.head.sha' | xargs -I{} gh api "repos/$GH_REPO/commits/{}" --jq '.commit.committer.date')
asked=$(gh api "repos/$GH_REPO/issues/$top/comments?per_page=100" \
  --jq "[.[] | select((.body | test(\"^@mergifyio queue\\\\b\")) and .created_at > \"$pushed\")] | length")
if [ "$asked" -gt 0 ]; then say "#$top was already queued since its last push."; exit 0; fi
say "Queuing the stack from its top, #$top."
run gh api -X POST "repos/$GH_REPO/issues/$top/comments" \
  -f body="@mergifyio queue

The whole stack (${numbers[*]/#/#}), from the top, so it is tested and lands together." > /dev/null
