#!/usr/bin/env bash
# Runs dotnet test with the arguments given, and says every 20 seconds how many tests have finished and how many
# failed. CI logs only failures and the totals (verbosity=minimal), so without this a test step sits silent for
# minutes. The counts come from the files the test assemblies write as each test ends (TimeLimitFramework,
# KSCRIPT_TEST_TIMES_DIR), so the variable must be set.
# With KSCRIPT_TEST_SHARD=i/n, the assemblies run only shard i of n of their test classes, and the line says so.
# Usage: run-tests.sh <dotnet test arguments...>
set -uo pipefail
folder="${KSCRIPT_TEST_TIMES_DIR:?Set KSCRIPT_TEST_TIMES_DIR to the folder the tests write their times to.}"
# Git Bash on Windows: a C:\ path doesn't glob, so use its /c/ form.
if command -v cygpath > /dev/null; then folder=$(cygpath -u "$folder"); fi
mkdir -p "$folder"
if [[ -n "${CI_WEIGHTS:-}" ]]; then
  printf '%s\n' "$CI_WEIGHTS" > "$folder/weights.json" || exit 1
  export KSCRIPT_TEST_WEIGHTS="$KSCRIPT_TEST_TIMES_DIR/weights.json"
  unset CI_WEIGHTS
fi
every="${KSCRIPT_TEST_PROGRESS_SECONDS:-20}"
shard="${KSCRIPT_TEST_SHARD:+, shard $KSCRIPT_TEST_SHARD}"

counts() {
  shopt -s nullglob
  local files=("$folder"/*.tsv)
  if [ ${#files[@]} -eq 0 ]; then echo "0 0"; return; fi
  awk -F'\t' '{ n++ } $2 == "Failed" { f++ } END { printf "%d %d\n", n, f }' "${files[@]}"
}

started=$SECONDS
(
  while sleep "$every"; do
    read -r done failed < <(counts)
    elapsed=$((SECONDS - started))
    printf '[%dm%02ds] %d tests finished, %d failed%s\n' $((elapsed / 60)) $((elapsed % 60)) "$done" "$failed" "$shard"
  done
) &
ticker=$!
trap 'kill "$ticker" 2>/dev/null' EXIT

dotnet test "$@"
status=$?
kill "$ticker" 2>/dev/null
wait "$ticker" 2>/dev/null
read -r done failed < <(counts)
elapsed=$((SECONDS - started))
printf '[%dm%02ds] Done: %d tests finished, %d failed%s\n' $((elapsed / 60)) $((elapsed % 60)) "$done" "$failed" "$shard"
exit $status
