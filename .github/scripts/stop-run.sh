#!/usr/bin/env bash
# Cancels the rest of this CI run: the last step of each job, run only when the job failed. One failed job already
# fails the train (or the pull request's check), so the other jobs' minutes tell nothing new, and the merge queue
# can split or retry the batch sooner. The job that failed has written its own failure report by then; the jobs
# this cancels show as cancelled, not failed. Needs `actions: write`.
set -uo pipefail
echo "::notice title=Run stopped::${JOB_NAME:-A job} failed, so the rest of this run is cancelled. Its failures are above and in the summary."
gh run cancel "$GITHUB_RUN_ID" --repo "$GITHUB_REPOSITORY" || true
