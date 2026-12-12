#!/usr/bin/env bash
# Link on the release's Debian 12 baseline. Keep the host's obj files and smoke tests separate.
set -euo pipefail
version=$(tr -d '[:space:]' < VERSION)
[[ "$version" =~ ^[0-9]+\.[0-9]+\.[0-9]+(-[0-9A-Za-z.-]+)?$ ]]
mkdir candidate
sdk=$(dirname "$(readlink -f "$(command -v dotnet)")")
git archive HEAD | docker run --rm -i -w /src \
  -v "$sdk:/usr/share/dotnet:ro" -v "$HOME/.nuget/packages:/root/.nuget/packages" \
  -v "$PWD/candidate:/out" -e DOTNET_NOLOGO -e DOTNET_CLI_TELEMETRY_OPTOUT \
  debian:bookworm-slim bash -eu -c '
    tar -xf -
    apt-get update
    apt-get install -y --no-install-recommends clang zlib1g-dev curl ca-certificates libicu72 git
    export PATH=/usr/share/dotnet:$PATH
    bash .github/scripts/publish-native.sh linux-x64 "$1"
    mkdir /out/native /out/lean
    find native -maxdepth 1 -type f ! -name "*.dbg" ! -name "*.pdb" -exec cp {} /out/native/ \;
    cp lean/KScriptLean /out/lean/
  ' bash "$version"
cp -r candidate/native native
cp -r candidate/lean lean
echo "artifact=linux-x64-aot-$(git rev-parse 'HEAD^{tree}')-$(dotnet --version)-$version" >> "$GITHUB_OUTPUT"
