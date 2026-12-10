#!/bin/sh
# Runs in the repository root on Linux. Uses a copy of the source for the probe.
set -eu
probe_tools=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
out=$1
rid=$2
case "$out" in /*) ;; *) echo 'Pass an absolute output directory' >&2; exit 1;; esac
mkdir -p "$out"
version=$(tr -d '\r\n' < VERSION)
dotnet publish KScriptLean/KScriptLean.csproj -r "$rid" -c Release -p:PublishAot=true -p:NuGetAudit=false -p:DebugType=none -p:StripSymbols=true "-p:Version=$version" -o "$out/release"

cc -O2 -fPIC -c "$probe_tools/stages.c" -o "$out/stages.o"
cat > "$out/probe.targets" <<'XML'
<Project>
  <ItemGroup Condition="'$(MSBuildProjectName)' == 'KScriptLean'">
    <NativeLibrary Include="$(ProbeObject)" />
    <LinkerArg Include="-Wl,-T,$(ProbeLinkerScript)" />
    <LinkerArg Include="-Wl,--wrap=RhInitialize,--wrap=InitializeModules,--wrap=__managed__Main,--wrap=RhpGetModuleSection" />
  </ItemGroup>
</Project>
XML
dotnet publish KScriptLean/KScriptLean.csproj -r "$rid" -c Release -p:PublishAot=true -p:NuGetAudit=false -p:DebugType=none -p:StripSymbols=true "-p:Version=$version" "-p:CustomAfterMicrosoftCommonTargets=$out/probe.targets" "-p:ProbeObject=$out/stages.o" "-p:ProbeLinkerScript=$probe_tools/hydrated.ld" -o "$out/bin"
