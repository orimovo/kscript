#!/usr/bin/env bash
# The queue smoke tests and the release must publish the same program runtime.
set -euo pipefail
rid=$1
version=$2
# A compressed bundle crashes during concurrent framework loads on macOS 26.
compress=true
if [[ "$rid" == osx-* ]]; then compress=false; fi
dotnet publish KScriptApp/KScriptApp.csproj --configuration Release --runtime "$rid" --self-contained \
  -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true \
  -p:EnableCompressionInSingleFile="$compress" -p:DebugType=none -p:Version="$version" --output runtime
