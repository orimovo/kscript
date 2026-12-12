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
# A pull request the queue never failed gets no "Merge queue" status at all: pending and success only replace a
# status that is already there. Leaving the queue for any other reason (a push, a manual dequeue) changes nothing:
# a push gives the pull request a new head commit, which starts without the status.
#
# The status is not required by any ruleset, so a red one never stops a pull request from being queued again.
#
# Environment: GH_REPO, PR (number), AUTHOR (comment author's login), BODY (comment body), COMMENT_URL, GH_TOKEN.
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

pull=$(gh api "repos/$GH_REPO/pulls/$PR")
head=$(jq -r '.head.sha' <<< "$pull")

# A closed batch cancels its checks. Retry once per PR head, only if the
# cancellation is still current and this PR qualifies for automatic admission.
retry_closed_batch() {
  if [ -z "${left:-}" ] || [ -z "${QUEUE_TOKEN:-}" ]; then return 0; fi
  jq -e --arg repo "$GH_REPO" '
    .state == "open" and .draft == false and .head.repo.full_name == $repo
    and .user.type == "User" and .mergeable != false
    and all(.labels[]; .name != "do-not-merge" and .name != "merge-last")
    and (.head.ref | startswith("release/") | not)
    and (.base.ref == "master" or any(.labels[]; .name == "stack"))
  ' <<< "$pull" >/dev/null || return 0

  local checks marker prior
  checks=$(gh api "repos/$GH_REPO/commits/$head/check-runs?per_page=100")
  jq -e '
    any(.check_runs[]; .app.slug == "github-actions" and .name == "PR check" and .conclusion == "success")
    and any(.check_runs[]; .app.slug == "mergify" and .name == "Mergify Merge Queue"
      and .status == "completed" and .output.title == "Dequeued — batch pull request closed")
  ' <<< "$checks" >/dev/null || return 0

  marker="<!-- retry-closed-batch:$head -->"
  prior=$(gh api --paginate "repos/$GH_REPO/issues/$PR/comments?per_page=100" --jq '.[].body')
  if [[ "$prior" == *"$marker"* ]]; then return 0; fi
  say "Requesting one new batch for #$PR at $head."
  if [ "${DRY_RUN:-}" != 1 ]; then
    GH_TOKEN=$QUEUE_TOKEN gh api -X POST "repos/$GH_REPO/issues/$PR/comments" -f body="@mergifyio queue

$marker" >/dev/null
  fi
}

# The commit Mergify dequeued ("Left the queue 01:09 · `8c54d2a`"). If the pull request has moved on since, this
# comment is about a commit nobody looks at any more.
if [ "$event" = 'dequeued' ]; then
  left=$(printf '%s\n' "$BODY" | grep -E 'Left the queue' | grep -oE "\`[0-9a-f]{7,40}\`" | tail -n 1 | tr -d '`' || true)
  if [ -n "$left" ] && [ "${head#"$left"}" = "$head" ]; then
    say "Mergify dequeued $left, but the pull request's head is now ${head:0:7}: nothing to mark."
    exit 0
  fi
  if [ "$(jq -r '.dequeue_reason.code' <<< "$payload")" = BATCH_PULL_REQUEST_CLOSED ]; then
    retry_closed_batch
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
    set_status failure "$description" "${url:-$COMMENT_URL}"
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
