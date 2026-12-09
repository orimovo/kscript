#!/usr/bin/env bash
# Shows on a pull request what the merge queue did with it, as a "Merge queue" commit status on its head commit
# (.github/workflows/merge-queue-status.yml runs this for each comment on a pull request).
#
# Mergify tells a pull request what happened in its queue status comment: a hidden JSON payload (state, and why it
# left the queue) above the text a person reads. When it takes a pull request out of the queue because its checks
# failed, nothing on the pull request turns red, as the failing run belongs to the batch's draft. So:
#
# - Mergify takes it out for failing checks, a time-out or a conflict: "Merge queue" fails, linking to the batch run
#   that failed and naming the failing jobs. Only the pull request Mergify blames gets this: when a batch fails,
#   Mergify splits it to find the culprit and dequeues only that one, so the others never turn red.
# - It goes back in (a "@mergifyio requeue" or "queue" comment, or Mergify saying it is queued again): pending.
# - It merges: success.
#
# - The first time it is taken out for failing checks or a time-out on a given head commit, it is put back in once, by
#   ticking "Requeue this pull request" in Mergify's comment. A single flaky test or a runner that crashed while
#   setting up then costs one more batch run instead of leaving a green pull request out of the queue until someone
#   notices. A second failure on the same commit is left out: that one is real, and needs a fix pushed.
#
# A pull request the queue never failed gets no "Merge queue" status at all: pending and success only replace a
# status that is already there. Leaving the queue for any other reason (a push, a manual dequeue) changes nothing:
# a push gives the pull request a new head commit, which starts without the status.
#
# The status is not required by any ruleset, so a red one never stops a pull request from being queued again.
#
# Environment: GH_REPO, PR (number), AUTHOR (comment author's login), BODY (comment body), COMMENT_ID, COMMENT_URL,
# GH_TOKEN, and REQUEUE_TOKEN (who ticks the requeue box; falls back to GH_TOKEN).
# DRY_RUN=1 prints the status instead of setting it.
set -euo pipefail

context='Merge queue'
max_description=140

say() { printf '%s\n' "$*"; }

# What the comment says: "dequeued <code>", "merged", "queued" (or another state of Mergify's), or "requeue".
event=''
payload=''
if [ "$AUTHOR" = 'mergify[bot]' ]; then
  payload=$(printf '%s\n' "$BODY" | sed -n '/-\*- Mergify Payload -\*-/,/-\*- Mergify Payload End -\*-/p' | sed '1d;$d')
  if [ -z "$payload" ] || ! state=$(jq -r '.state // empty' <<< "$payload" 2>/dev/null) || [ -z "$state" ]; then
    say "No Mergify payload in this comment."
    exit 0
  fi
  event=$state
elif printf '%s\n' "${BODY//·/}" | grep -Eqi '^[[:space:]]*@mergifyio[[:space:]]+(re)?queue\b'; then
  event='requeue'
else
  say "Not a merge queue comment."
  exit 0
fi

head=$(gh api "repos/$GH_REPO/pulls/$PR" --jq '.head.sha')

# The commit Mergify dequeued ("Left the queue 01:09 · `8c54d2a`"). If the pull request has moved on since, this
# comment is about a commit nobody looks at any more.
if [ "$event" = 'dequeued' ]; then
  left=$(printf '%s\n' "$BODY" | grep -E 'Left the queue' | grep -oE '`[0-9a-f]{7,40}`' | tail -n 1 | tr -d '`' || true)
  if [ -n "$left" ] && [ "${head#"$left"}" = "$head" ]; then
    say "Mergify dequeued $left, but the pull request's head is now ${head:0:7}: nothing to mark."
    exit 0
  fi
fi

# The latest "Merge queue" status on the head commit, as "state<TAB>description".
current=$(gh api "repos/$GH_REPO/commits/$head/statuses?per_page=100" \
  --jq "[.[] | select(.context == \"$context\")][0] // empty | \"\\(.state)\t\\(.description)\"")

set_status() {
  local state=$1 description=$2 url=$3
  description=${description:0:$max_description}
  if [ "$current" = "$state"$'\t'"$description" ]; then
    say "\"$context\" is already $state: $description"
    return
  fi
  say "\"$context\" on ${head:0:7}: $state: $description ($url)"
  if [ "${DRY_RUN:-}" = 1 ]; then return; fi
  gh api -X POST "repos/$GH_REPO/statuses/$head" -f state="$state" -f context="$context" \
    -f description="$description" -f target_url="$url" > /dev/null
}

case "$event" in
  dequeued)
    code=$(jq -r '.dequeue_reason.code // ""' <<< "$payload")
    label=$(jq -r '.dequeue_reason.label // "left the queue"' <<< "$payload")
    case "$code" in
      *FAIL*|*TIMEOUT*|*CONFLICT*) ;;
      *) say "Left the queue for another reason ($code): nothing to mark."; exit 0 ;;
    esac
    # The jobs that failed, by their own names ("Budgets (linux)"), leaving out the two that only sum them up.
    jobs=$(jq -r '[.dequeue_reason.checks // [] | .[] | select(. != "ci-ok" and . != "Train result")
      | sub("^.* / "; "")] | join(", ")' <<< "$payload")
    description="Failed in the merge queue: ${jobs:-$label}"
    # The batch run that failed: the first job link under "Failing checks:", as its whole run.
    url=$(printf '%s\n' "$BODY" | sed -n '/^Failing checks:/,$p' |
      grep -oE 'https://github\.com/[^)]*/actions/runs/[0-9]+' | head -n 1 || true)
    first_failure=false
    if [ -z "$current" ]; then first_failure=true; fi
    set_status failure "$description" "${url:-$COMMENT_URL}"
    case "$code" in
      *CONFLICT*) say "A conflict needs a fix: not put back in." ;;
      *)
        if [ "$first_failure" != true ]; then
          say "The queue already failed ${head:0:7} once: not put back in again."
        elif ! printf '%s\n' "$BODY" | grep -q '^- \[ \] Requeue this pull request'; then
          say "No requeue box in this comment."
        else
          say "First failure on ${head:0:7}: putting it back in the queue once."
          if [ "${DRY_RUN:-}" != 1 ]; then
            printf '%s' "$BODY" | sed 's/^- \[ \] Requeue this pull request/- [x] Requeue this pull request/' |
              jq -Rs '{body: .}' |
              GH_TOKEN=${REQUEUE_TOKEN:-$GH_TOKEN} gh api -X PATCH "repos/$GH_REPO/issues/comments/$COMMENT_ID" --input - > /dev/null
          fi
        fi
        ;;
    esac
    ;;
  merged)
    if [ -z "$current" ]; then say "Merged, and the queue never failed it."; exit 0; fi
    set_status success 'Merged by the merge queue' "$COMMENT_URL"
    ;;
  *)
    # requeue, or any state of Mergify's that means it is in the queue again.
    if [ "${current%%$'\t'*}" != failure ]; then say "In the queue ($event), with nothing to clear."; exit 0; fi
    set_status pending 'Back in the merge queue after a failure' "$COMMENT_URL"
    ;;
esac
