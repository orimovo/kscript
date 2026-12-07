#!/usr/bin/env bash
# Builds this checkout's kscript and puts it on the PATH as kscript, for
# site.yml: it runs the site's environment, deploys it and translates the docs.
set -euo pipefail
dotnet build KScriptApp/KScriptApp.csproj --configuration Release --nologo -v quiet
bin="$RUNNER_TEMP/kscript-bin"
mkdir -p "$bin"
printf '#!/bin/sh\nexec dotnet "%s" "$@"\n' "$PWD/KScriptApp/bin/Release/net10.0/KScript.dll" > "$bin/kscript"
chmod +x "$bin/kscript"
echo "$bin" >> "$GITHUB_PATH"
