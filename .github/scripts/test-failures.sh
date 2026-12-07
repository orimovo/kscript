#!/usr/bin/env bash
# Runs test-failures.py with whichever Python the runner has (python3 on Linux and macOS, python on Windows).
# Usage: test-failures.sh <folder> <job name>
set -euo pipefail
py=python3
if [ "${RUNNER_OS:-}" = Windows ] || ! command -v python3 > /dev/null; then py=python; fi
"$py" "$(dirname "$0")/test-failures.py" "$@"
