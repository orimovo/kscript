#!/usr/bin/env bash
# Supplemental collector. PMU permissions and optional tools vary by hosted image.
set -u
output=$1
candidate=$2
baseline=$3
tiny=$4
mkdir -p "$output"
output=$(cd "$output" && pwd)
cd "$(dirname "$0")/.." || exit 1
export LC_ALL=C
command -v perf > "$output/perf-tool.txt" || true
cat /proc/sys/kernel/perf_event_paranoid >> "$output/perf-tool.txt"
for kind in baseline candidate tiny; do
  case "$kind" in
    baseline) argv=("$baseline" kscript/hello.kscript);;
    candidate) argv=("$candidate" kscript/hello.kscript);;
    tiny) argv=("$tiny" hello);;
  esac
  if [[ ! -x "${argv[0]}" ]]; then
    echo "Missing ${argv[0]}" > "$output/$kind-unavailable.txt"
    continue
  fi
  env LD_DEBUG=statistics "${argv[@]}" > "$output/$kind-ld-stdout.txt" 2> "$output/$kind-ld.txt"
  if command -v strace >/dev/null; then
    strace -f -c -o "$output/$kind-strace.txt" "${argv[@]}" > "$output/$kind-strace-stdout.txt" 2> "$output/$kind-strace-errors.txt" || true
  else
    echo "strace is unavailable" > "$output/$kind-strace.txt"
  fi
done

# Prefer CPU cycles but allow the software CPU-clock event when hardware counters are unavailable.
for event in cycles:u cpu-clock:u; do
  if perf stat -e "$event" -- /usr/bin/true >> "$output/perf-tool.txt" 2>&1; then
    printf '%s\n' "$event" >> "$output/perf-tool.txt"
    if perf record -F 99 -e "$event" -g -o "$output/perf.data" -- bash -c \
      'for ((i=0; i<1000; i++)); do "$1" kscript/hello.kscript > /dev/null || exit 1; done' _ "$candidate" \
      >> "$output/perf-tool.txt" 2>&1; then
      perf report --stdio --comms KScriptLean -i "$output/perf.data" > "$output/perf-report.txt" 2>> "$output/perf-tool.txt"
      # Retain the exact image and any split symbols for offline inspection of the recorded addresses.
      cp "$candidate" "$output/KScriptLean"
      if [[ -f "$candidate.dbg" ]]; then cp "$candidate.dbg" "$output/KScriptLean.dbg"; fi
      exit 0
    fi
  fi
done
echo "CPU profile unavailable; see perf-tool.txt" > "$output/perf-report.txt"
