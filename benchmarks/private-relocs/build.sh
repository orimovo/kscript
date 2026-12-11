#!/bin/bash
set -euo pipefail
probe=$(cd "$(dirname "$0")" && pwd)
out=${KS_RESULTS:?}
mkdir -p "$out"

rid=${1:-linux-arm64}
cat >/tmp/link.targets <<'XML'
<Project>
<ItemGroup Condition="'$(MSBuildProjectName)' == 'KScriptLean' and '$(ProbeTable)' == 'true'">
  <LinkerArg Include="/tmp/fixups.o" />
</ItemGroup>
</Project>
XML
proj=KScriptLean/KScriptLean.csproj
flags=(-r "$rid" -c Release -p:PublishAot=true -p:IlcDehydrate=false -p:NuGetAudit=false -p:DebugType=none -p:StripSymbols=true "-p:Version=$(cat VERSION)" -p:CustomAfterMicrosoftCommonTargets=/tmp/link.targets)
for mode in control table populated; do
 modeflags=()
 if [[ "$mode" != control ]]; then
  mv "KScriptLean/bin/Release/net10.0/$rid/native/KScriptLean" "/tmp/previous-$mode"
  opt=()
  if [[ "$mode" == populated ]]; then opt=(-DPROBE_PREFAULT); fi
  clang -fPIE -O3 "${opt[@]}" -c "$probe/fixups.c" -o /tmp/fixups.o
  modeflags+=(-p:ProbeTable=true)
 fi
 dotnet publish "$proj" "${flags[@]}" "${modeflags[@]}" -o "/tmp/out/$mode" >"$out/$mode.log" 2>&1 || { tail -5 "$out/$mode.log"; exit 1; }
 bin="/tmp/out/$mode/KScriptLean"
 readelf -lWdV "$bin" > "$out/$mode.elf"
 grep -q 'Flags:.*PIE' "$out/$mode.elf"
 grep -q 'GNU_RELRO' "$out/$mode.elf"
 grep -q 'GNU_STACK .* RW ' "$out/$mode.elf"
 if grep -Eq 'TEXTREL|GLIBC_ABI_DT_RELR' "$out/$mode.elf"; then exit 1; fi
 if [[ "$mode" != control ]]; then
  diff <(grep 'Name: GLIBC_' "$out/control.elf" | sed -E 's/.*Name: ([^ ]+).*/\1/' | sort -u) <(grep 'Name: GLIBC_' "$out/$mode.elf" | sed -E 's/.*Name: ([^ ]+).*/\1/' | sort -u)
 fi
 stat -c "%s" "$bin"
 test "$("$bin" benchmarks/kscript/hello.kscript)" = hello
 if [[ "$mode" == control ]]; then python3 "$probe/table.py" "KScriptLean/obj/Release/net10.0/$rid/native/KScriptLean.o"; fi
done
python3 "$probe/bench.py" | tee "$out/timings.txt"
