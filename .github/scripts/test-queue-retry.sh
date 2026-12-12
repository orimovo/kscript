#!/usr/bin/env bash
# Run from the repository root. All GitHub requests are local fixtures.
set -euo pipefail
export GH_REPO=orimovo/kscript PR=42 QUEUE_TOKEN=test AUTHOR='mergify[bot]' COMMENT_URL=test
# shellcheck disable=SC2016 # Literal Markdown code span.
export BODY='<!---
-*- Mergify Payload -*-
{"state":"dequeued","dequeue_reason":{"code":"BATCH_PULL_REQUEST_CLOSED"}}
-*- Mergify Payload End -*-
-->
Left the queue | 15:20 | `abcdef0` |'
export fixture_pull='{"state":"open","draft":false,"head":{"sha":"abcdef012","ref":"feature","repo":{"full_name":"orimovo/kscript"}},"base":{"ref":"master"},"user":{"type":"User"},"labels":[]}'
export fixture_checks='{"check_runs":[{"app":{"slug":"github-actions"},"name":"PR check","conclusion":"success"},{"app":{"slug":"mergify"},"name":"Mergify Merge Queue","status":"completed","output":{"title":"Dequeued — batch pull request closed"}}]}'

gh() {
  case "$*" in
    *' -X POST '*) echo "POST $*" >&2 ;;
    */pulls/42) echo "$fixture_pull" ;;
    */check-runs*) echo "$fixture_checks" ;;
    */comments*) echo "${fixture_prior:-}" ;;
    */statuses*) echo '' ;;
    *) echo "Unexpected request $*" >&2; exit 1 ;;
  esac
}
export -f gh
expect() {
  local result actual=no
  result=$(bash .github/scripts/merge-queue-status.sh 2>&1)
  if [[ $result == *'POST '* ]]; then actual=yes; fi
  if [[ $actual != "$1" ]]; then echo "Expected retry=$1, got $result" >&2; exit 1; fi
}
expect yes
fixture_pull=$(jq '.base.ref="parent" | .labels=[{"name":"stack"}]' <<< "$fixture_pull") expect yes
for change in '.draft=true' '.state="closed"' '.head.sha="1234567"' '.base.ref="other"' '.user.type="Bot"' \
              '.head.repo.full_name="fork/repo"' '.mergeable=false' '.head.ref="release/v1"' \
              '.labels=[{"name":"do-not-merge"}]' '.labels=[{"name":"merge-last"}]'; do
  fixture_pull=$(jq "$change" <<< "$fixture_pull") expect no
done
fixture_prior='<!-- retry-closed-batch:abcdef012 -->' expect no
AUTHOR=someone expect no
BODY=${BODY/BATCH_PULL_REQUEST_CLOSED/PR_DEQUEUED} expect no
fixture_checks=${fixture_checks/success/failure} expect no
fixture_checks=${fixture_checks/completed/in_progress} expect no
QUEUE_TOKEN='' expect no
DRY_RUN=1 expect no
