#!/bin/sh
set -eu
testdir=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)
result=${1:?pass an absolute output directory}
case "$result" in /*) ;; *) exit 2;; esac
rid=${2:-linux-x64}
mkdir -p "$result"
cc -O2 -fPIC -c "$testdir/stages.c" -o "$result/stages.o"
for variant in baseline nofrozen
do
  no=false
  if [ "$variant" = nofrozen ]; then no=true; fi
  for probe in true false
  do
    out="$result/$variant-$probe"
    mkdir -p "$out" "$result/work-$variant-$probe/native"
    dotnet publish KScriptLean/KScriptLean.csproj -r "$rid" -c Release -p:PublishAot=true -p:IlcDehydrate=false -p:NuGetAudit=false -p:DebugType=none -p:StripSymbols=true -p:Version=0.68.1 "-p:CustomAfterMicrosoftCommonTargets=$testdir/probe.targets" "-p:NativeIntermediateOutputPath=$result/work-$variant-$probe/native/" "-p:NativeOutputPath=$result/work-$variant-$probe/out/" "-p:ProbeNoFrozen=$no" "-p:ProbeStages=$probe" "-p:ProbeObject=$result/stages.o" -o "$out" > "$out/build.log" 2>&1 || { tail -30 "$out/build.log"; exit 1; }
    rsp="$result/work-$variant-$probe/native/KScriptLean.ilc.rsp"
    if [ "$no" = true ]; then grep -qx -- '--nopreinitstatics' "$rsp"; else ! grep -qx -- '--nopreinitstatics' "$rsp"; fi
    ! grep -qx -- '--dehydrate' "$rsp"
    test -x "$out/KScriptLean"
    "$out/KScriptLean" benchmarks/kscript/hello.kscript > "$out/hello.stdout" 2>"$out/hello.stderr"
    grep -qx hello "$out/hello.stdout"
    if [ "$probe" = true ]; then test -s "$out/hello.stderr"; else test ! -s "$out/hello.stderr"; fi
    readelf -W -lSdV "$out/KScriptLean" > "$out/elf.txt"
    sha256sum "$out/KScriptLean"
  done
done
python3 "$testdir/measure.py" "$result"
