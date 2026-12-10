#!/usr/bin/env bash
set -euo pipefail
out=${1:?output directory}
mkdir -p "$out"/{control,chains}
out=$(cd "$out" && pwd)
cat > "$out/link.targets" <<'XML'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'KScriptLean' and '$(ProbeUseChainedFixups)' == 'true'">
    <LinkerArg Include="-Wl,-fixup_chains" />
  </ItemGroup>
</Project>
XML
sdk=("${FIXUPS_DOTNET_HOST:-dotnet}")
if [[ -n "${FIXUPS_SDK_DLL:-}" ]]; then sdk+=("$FIXUPS_SDK_DLL"); fi
project=KScriptLean/KScriptLean.csproj
args=(-c Release -r osx-x64 -p:PublishAot=true -p:DebugType=none -p:StripSymbols=true "-p:Version=$(cat VERSION)" "-p:CustomAfterMicrosoftCommonTargets=$out/link.targets" -p:NuGetAudit=false)
"${sdk[@]}" publish "$project" "${args[@]}" -o "$out/control" > "$out/control.log" || { tail -100 "$out/control.log"; exit 1; }
native=KScriptLean/bin/Release/net10.0/osx-x64/native
object=KScriptLean/obj/Release/net10.0/osx-x64/native/KScriptLean.o
shasum -a 256 "$object" > "$out/object-before.sha256"
stat -f '%i %m %z' "$object" > "$out/object-before.stat"
mv "$native/KScriptLean" "$out/unmodified-link"
"${sdk[@]}" publish "$project" "${args[@]}" --no-restore -p:ProbeUseChainedFixups=true -o "$out/chains" > "$out/chains.log" || { tail -100 "$out/chains.log"; exit 1; }
shasum -a 256 -c "$out/object-before.sha256"
stat -f '%i %m %z' "$object" > "$out/object-after.stat"
diff -u "$out/object-before.stat" "$out/object-after.stat"
