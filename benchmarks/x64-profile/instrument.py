"""Inject runtime-selectable stops into a disposable copy of the real release source."""
from pathlib import Path

program = Path("KScriptLean/Program.cs")
source = program.read_text()
marks = {
    "            WorkingFolder.Remember();":
        "            StartupProbe.Enter(args);\n            WorkingFolder.Remember();",
    "            if (script != null && LeanRun.Run(":
        "            StartupProbe.Mark(2);\n            if (script != null && LeanRun.Run(",
    "                var interpreter = new Interpreter(host, options: options);":
        "                var interpreter = new Interpreter(host, options: options);\n                StartupProbe.Mark(3);",
    "                    module = text == null ? interpreter.Load(path) : interpreter.LoadText(text, path);":
        "                    module = text == null ? interpreter.Load(path) : interpreter.LoadText(text, path);\n                    StartupProbe.Mark(4);",
    "                return interpreter.Run(module);":
        "                int result = interpreter.Run(module);\n                StartupProbe.Mark(5);\n                return result;",
}
for anchor, replacement in marks.items():
    if source.count(anchor) != 1:
        raise SystemExit(f"Expected one diagnostic anchor in {program}: {anchor}")
    source = source.replace(anchor, replacement)
program.write_text(source)
program.with_name("StartupProbe.cs").write_text("""
using System;
using System.Runtime.InteropServices;

namespace KScript.Lean;

internal static class StartupProbe
{
    private static int target;

    // Use precisely the parent's clock epoch and units, including on macOS.
    [StructLayout(LayoutKind.Sequential)]
    private struct Timespec { internal long Seconds; internal long Nanoseconds; }

    [DllImport("libc", EntryPoint = "clock_gettime")]
    private static extern int ClockGetTime(int clock, out Timespec timestamp);

    private static long Now()
    {
        if (ClockGetTime(OperatingSystem.IsMacOS() ? 6 : 1, out var time) != 0)
            throw new InvalidOperationException("clock_gettime(CLOCK_MONOTONIC) failed");
        return time.Seconds * 1_000_000_000L + time.Nanoseconds;
    }

    internal static void Enter(string[] args)
    {
        long entry = Now();
        if (args.Length == 2 && args[1].Length == 1)
            target = args[1][0] - '0';
        if (target == 1)
            End(entry);
    }

    internal static void Mark(int stage)
    {
        if (stage == target) End(Now());
    }

    private static void End(long timestamp)
    {
        Console.Error.WriteLine(timestamp);
        Environment.Exit(0);
    }
}
""")
