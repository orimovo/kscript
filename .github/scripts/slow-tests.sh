#!/usr/bin/env bash
# Lists the tests that took at least the given milliseconds, slowest first, as Markdown for a job summary, from the
# files the test assemblies write to KSCRIPT_TEST_TIMES_DIR (TimeLimitFramework): one "ms<TAB>Passed|Failed<TAB>Name"
# line per test. The test log shows only failures, so it can't say which passes were slow.
# Usage: slow-tests.sh <folder> <milliseconds>
set -euo pipefail
folder="$1"
limit="$2"
shopt -s nullglob
files=("$folder"/*.tsv)
[ ${#files[@]} -gt 0 ] || { echo "No test times in $folder."; exit 0; }
rows=$(awk -F'\t' -v OFS='\t' -v limit="$limit" '$1 + 0 >= limit + 0 { print $1, $2, $3 }' "${files[@]}" | sort -t$'\t' -k1,1nr)
count=$(printf '%s' "$rows" | grep -c . || true)
echo "### Tests over ${limit} ms: ${count}"
echo
[ "$count" -eq 0 ] && exit 0
echo "Make these faster, or mark them [Trait(\"Speed\", \"Slow\")] with why."
echo
echo "| ms | Result | Test |"
echo "|---:|---|---|"
printf '%s\n' "$rows" | awk -F'\t' '{ gsub(/\|/, "\\|", $3); printf "| %s | %s | %s |\n", $1, $2, $3 }'
