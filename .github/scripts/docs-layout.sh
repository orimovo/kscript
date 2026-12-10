#!/usr/bin/env bash
# Exports this checkout's docs as the website publishes them (site/_docs/export.json) and opens every page in
# Chromium to check its layout holds (deploy/checks/docs-layout.cjs): CI's "Docs layout" job, on a pull request or
# merge queue batch that changes the docs. It used to run only on the live site after a release was published, so
# a too-wide table first showed up as a failed deploy.
#
# The website's docs read the site's stylesheet, /assets/docs-theme.css, which the site builds from
# site/assets/docs-theme.ks.css: kscript serve hands it over once, and a plain file server then serves it, its
# fonts and the docs, as nginx does on the server.
#
#   KSCRIPT="dotnet KScriptApp/bin/Release/net10.0/KScript.dll" .github/scripts/docs-layout.sh
#
# KSCRIPT is the command that runs kscript (default: kscript on the PATH). Needs python3, curl and docker, or set
# DOCS_LAYOUT_NODE=node to run the check with a node that has the playwright package and its Chromium.
set -euo pipefail
kscript=${KSCRIPT:-kscript}
root=$(mktemp -d)
serve=''
http=''
trap 'kill $serve $http 2>/dev/null || true' EXIT

$kscript docs --export-to "$root/docs/dev" --config site/_docs/export.json

$kscript serve site --port 8081 --no-reload --no-jit > "$root/serve.log" 2>&1 &
serve=$!
mkdir -p "$root/assets"
if ! curl -fsS --retry 60 --retry-delay 2 --retry-all-errors -o "$root/assets/docs-theme.css" http://localhost:8081/assets/docs-theme.css; then
  cat "$root/serve.log"
  exit 1
fi
kill "$serve"
serve=''
cp -r site/assets/fonts "$root/assets/"

python3 -m http.server 8090 --bind 127.0.0.1 --directory "$root" > /dev/null 2>&1 &
http=$!
curl -fsS --retry 30 --retry-delay 1 --retry-all-errors -o /dev/null http://127.0.0.1:8090/docs/dev/index.html

url=http://localhost:8090/docs/dev/
if [ -n "${DOCS_LAYOUT_NODE:-}" ]; then
  "$DOCS_LAYOUT_NODE" deploy/checks/docs-layout.cjs "$url"
else
  docker run --rm --network host -v "$PWD/deploy/checks:/checks:ro" mcr.microsoft.com/playwright:v1.65.2-noble sh -c '
    cd /tmp && npm install --silent --no-save playwright@1.65.2 > /dev/null &&
    NODE_PATH=/tmp/node_modules node /checks/docs-layout.cjs "$1"' \
    sh "$url"
fi
