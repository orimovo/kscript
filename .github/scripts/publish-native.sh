#!/usr/bin/env bash
# Keep the queue's Linux binaries and a clean release build on the same settings.
set -euo pipefail
rid=$1
version=$2
publish() {
  dotnet publish "$1/$1.csproj" --configuration Release --runtime "$rid" \
    -p:PublishAot=true -p:TrimmerSingleWarn=false -p:DebugType=none -p:StripSymbols=true \
    -p:Version="$version" --output "$2"
}
publish KScriptApp native
publish KScriptLean lean
