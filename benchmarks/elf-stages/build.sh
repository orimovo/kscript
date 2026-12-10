#!/bin/sh
# Runs in the repository root on Linux. Uses a copy of the source for the probe.
set -eu
probe_tools=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
out=$1
rid=$2
case "$out" in /*) ;; *) echo 'Pass an absolute output directory' >&2; exit 1;; esac
mkdir -p "$out"
cc -O2 -fPIC -c "$probe_tools/stages.c" -o "$out/stages.o"
cat > "$out/probe.targets" <<'XML'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'KScriptLean'">
    <NativeLibrary Include="$(ProbeObject)" />
    <LinkerArg Include="-Wl,--wrap=RhInitialize,--wrap=InitializeModules,--wrap=__managed__Main" />
  </ItemGroup>
</Project>
XML
dotnet publish KScriptLean/KScriptLean.csproj -r "$rid" -c Release -p:PublishAot=true -p:NuGetAudit=false -p:DebugType=none -p:StripSymbols=true -p:Version=0.68.0 "-p:CustomAfterMicrosoftCommonTargets=$out/probe.targets" "-p:ProbeObject=$out/stages.o" -o "$out/bin"
