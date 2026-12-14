#!/usr/bin/env bash
# Runs the samples and a new project of each kind through kscript: run, check, fmt --check, test, the data sample's
# migrations and seeder, and the kscript make generators. The test jobs run it on every OS after the unit tests.
#
#   .github/scripts/check-samples.sh "dotnet $PWD/KScriptApp/bin/Release/net11.0/KScript.dll"
set -euo pipefail

k="$1"

group() { echo "::endgroup::"; echo "::group::$1"; }
echo "::group::Run sample script"
$k samples/scripts/oldest.kscript

group "Check KScript 2 samples"
$k check libraries samples/scripts samples/xml samples/life-lab samples/http-app samples/auth-app samples/storage samples/documents \
  samples/queue-app samples/data samples/search samples/task-board samples/chat samples/programs --warnings-as-errors

group "Check KScript formatting"
$k fmt --check libraries samples/scripts samples/xml samples/life-lab samples/http-app samples/auth-app samples/storage \
  samples/documents samples/queue-app samples/data samples/search samples/task-board samples/chat samples/types samples/programs "Example Sites/team"

group "Run KScript tests"
# samples/scripts/tests/performance and samples/programs hold time budgets: run them alone, so other workers don't slow
# them down. Every other test file under samples/scripts runs in parallel.
scripts=()
while IFS= read -r file; do scripts+=("$file"); done < <(find samples/scripts -path samples/scripts/tests/performance -prune \
  -o -type f \( -name '*.test.kscript' -o -name '*.test.ks.xml' \) -print | sort)
$k test "${scripts[@]}" samples/xml samples/life-lab samples/auth-app samples/queue-app samples/data samples/search samples/task-board samples/chat --compact --parallel ${KSCRIPT_JUNIT_DIR:+--junit "$KSCRIPT_JUNIT_DIR/samples-1.xml"}
$k test samples/scripts/tests/performance samples/programs --compact ${KSCRIPT_JUNIT_DIR:+--junit "$KSCRIPT_JUNIT_DIR/samples-2.xml"}

group "Run the data sample's migrations and seeder"
$k db migrate --seed --project samples/data --no-ansi < /dev/null
# The migrations make the tables the models want, so there is nothing to write.
diff=$($k db diff --pretend --project samples/data --no-ansi < /dev/null)
echo "$diff"
grep -q "Nothing to write" <<< "$diff"

group "Check a new project (kscript make project)"
cd "${RUNNER_TEMP:-$(mktemp -d)}"
$k make project new-app
$k check new-app --warnings-as-errors
$k fmt --check new-app
$k test new-app --compact --parallel
$k agents --check new-app
$k make project xml-app --syntax xml
$k check xml-app --warnings-as-errors
$k fmt --check xml-app
$k test xml-app --compact --parallel
$k agents --check xml-app
$k make project bare-tool --bare
$k check bare-tool --warnings-as-errors
$k test bare-tool --compact --parallel
$k agents --check bare-tool
$k bare-tool/main.kscript
$k make project bare-app --bare --web --api --desktop
$k check bare-app --warnings-as-errors
$k fmt --check bare-app
$k test bare-app --compact --parallel
$k agents --check bare-app

group "Run the kscript make generators"
# Routes add themselves to routes/, and everything they make checks and formats cleanly.
cd bare-app
$k make route users
$k make route "users/{id}" --where "id: int"
$k make route users --method post
$k make route people --resource --api
$k make route about --view about
$k make request NewPerson --fields "name: string, age?: int"
$k make middleware secure-headers
# Use it from a route file, as make's hint says, so check below has nothing to warn about.
perl -0pi -e 's|(import "\.\./controllers/hello\.kscript" as hello\n)|$1import "../middleware/secure-headers.kscript"\n|; s|Routes \{\n|Routes {\n  Middleware(use: secure_headers)\n|' routes/api.kscript
$k make type Repo --fields "name: string, stars: int"
$k make enum Size --values small,medium,large
$k make error PaymentFailed --status 402 --extends Validation --fields "order: int, reason?: string"
$k make css theme
$k check . --warnings-as-errors
$k fmt --check .
$k routes .
$k test . --compact --parallel
# A message whose {$name} the shell has swapped for {} is refused, not written as code that doesn't parse.
echo "The ERROR below is expected: make error must refuse this message and write nothing."
if $k make error OrderNotFound --message "No order {}" --fields "id: int" -n; then
  echo "kscript make error wrote a message with an empty {}" >&2
  exit 1
fi
if [ -e errors/order-not-found.kscript ]; then
  echo "kscript make error wrote errors/order-not-found.kscript after refusing its message" >&2
  exit 1
fi
$k make error OrderNotFound --extends NotFound --message 'No order {$id}' --fields "id: int"
$k check . --warnings-as-errors
cd ..

group "kscript make auth on a one-line kscript.json"
# The password rule goes inside the braces, so the project still loads.
mkdir one-line-app
echo '{ "name": "one-line-app" }' > one-line-app/kscript.json
$k make auth --dir one-line-app -n
$k check one-line-app --warnings-as-errors
$k fmt --check one-line-app
$k routes one-line-app
echo "::endgroup::"
