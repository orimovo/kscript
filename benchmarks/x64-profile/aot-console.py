"""Time a tiny Native AOT console, the candidate CLI and PHP separately from acceptance."""
import argparse
import json
import os
from pathlib import Path
import random
import shutil
import statistics
import subprocess
import sys
import tempfile

benchmarks = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(benchmarks))
from run import measure

PROJECT = """<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework>
    <PublishAot>true</PublishAot><ConcurrentGarbageCollection>false</ConcurrentGarbageCollection>
    <IlcDehydrate Condition="$(RuntimeIdentifier.StartsWith('osx-'))">false</IlcDehydrate>
  </PropertyGroup>
  <ItemGroup><RuntimeHostConfigurationOption Include="System.GC.ConserveMemory" Value="5" /></ItemGroup>
  <Import Project="$(LeanMacShims)" Condition="$(RuntimeIdentifier.StartsWith('osx-'))" />
</Project>
"""


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--release", type=Path, required=True)
    parser.add_argument("--report", type=Path, required=True)
    parser.add_argument("--rid", choices=("linux-x64", "osx-x64", "osx-arm64"), required=True)
    parser.add_argument("--publish-dir", type=Path)
    parser.add_argument("--runs", type=int, default=101)
    args = parser.parse_args()
    php = shutil.which("php")
    if not php:
        parser.error("PHP is missing")
    with tempfile.TemporaryDirectory(prefix="kscript-aot-floor-") as temp:
        folder = Path(temp)
        project = folder / "TinyConsole.csproj"
        project.write_text(PROJECT)
        (folder / "Program.cs").write_text("System.Console.WriteLine(args[0]);\n")
        out = args.publish_dir.resolve() if args.publish_dir else folder / "publish"
        shims = benchmarks.parent / "KScriptLean/MacNativeLibraries.targets"
        subprocess.run(["dotnet", "publish", str(project), "-c", "Release", "-r", args.rid,
                        "-p:Version=0.68.0", "-p:DebugType=none", "-p:StripSymbols=true",
                        f"-p:LeanMacShims={shims}", "-o", str(out)], check=True)
        commands = {"tiny-aot": [str(out / "TinyConsole"), "hello"],
                    "kscript": [str(args.release.resolve()), "kscript/hello.kscript"],
                    "php": [php, "-n", "-d", "memory_limit=512M", "php/hello.php"]}
        rng = random.Random(6501)
        rows = []
        for _ in range(args.runs):
            row = {}
            for name in rng.sample(list(commands), len(commands)):
                sample = measure(commands[name], "hello", os.environ, 30, None)
                if "error" in sample:
                    raise RuntimeError(f"{name}: {sample['error']}")
                row[name] = sample["wall_seconds"]
            rows.append(row)
        medians = {n: statistics.median(r[n] for r in rows) for n in commands}
        print("Standalone Native AOT console comparison (median seconds)", medians)
        args.report.write_text(json.dumps({"runs": args.runs, "seed": 6501, "median_seconds": medians,
                                          "rounds_seconds": rows, "commands": commands}, indent=2) + "\n")


if __name__ == "__main__":
    main()
