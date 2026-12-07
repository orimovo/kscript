#!/usr/bin/env bash
# Lists the tests that took at least the given milliseconds, slowest first, as Markdown for a job summary, from the
# log of dotnet test with --logger "console;verbosity=normal" ("  Passed Name [123 ms]", "  Failed Name [1 s]").
# Usage: slow-tests.sh <log> <milliseconds>
set -euo pipefail
log="$1"
limit="$2"
[ -f "$log" ] || { echo "No test log at $log."; exit 0; }
rows=$(sed -E 's/\x1b\[[0-9;]*m//g' "$log" \
  | sed -nE 's/^ *(Passed|Failed) (.+) \[([0-9.]+) (ms|s)\]$/\3\t\4\t\1\t\2/p' \
  | awk -F'\t' -v OFS='\t' -v limit="$limit" '{ ms = $2 == "s" ? $1 * 1000 : $1; if (ms + 0 >= limit + 0) print int(ms), $3, $4 }' \
  | sort -t$'\t' -k1,1nr)
count=$(printf '%s' "$rows" | grep -c . || true)
echo "### Tests over ${limit} ms: ${count}"
echo
[ "$count" -eq 0 ] && exit 0
echo "Times logged as whole seconds are rounded. Make these faster, or mark them [Trait(\"Speed\", \"Slow\")] with why."
echo
echo "| ms | Result | Test |"
echo "|---:|---|---|"
printf '%s\n' "$rows" | awk -F'\t' '{ gsub(/\|/, "\\|", $3); printf "| %s | %s | %s |\n", $1, $2, $3 }'
