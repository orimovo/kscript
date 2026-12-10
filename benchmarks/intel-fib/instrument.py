"""Instrument a disposable copy only. The ordinary process timing uses an earlier untouched publish."""
from pathlib import Path
import json
import sys

shim = Path(sys.argv[1]).resolve()
source = Path('KScript.Core/Runtime/FibPhase.cs')
source.write_text('namespace KScript.Runtime; public static class FibPhase { '
                  '[System.Runtime.InteropServices.DllImport(' + json.dumps(str(shim)) +
                  ', EntryPoint="fib_mark")] public static extern void Mark(int stage); }\n')


def patch(path, pairs):
    file = Path(path)
    text = file.read_text()
    for before, after in pairs:
        if text.count(before) != 1:
            raise ValueError(f"expected exactly one phase anchor in {file}: {before}")
        text = text.replace(before, after)
    file.write_text(text)


patch("KScriptLean/Program.cs", [
    ("            WorkingFolder.Remember();", "            FibPhase.Mark(1);\n            WorkingFolder.Remember();"),
    ("            if (script != null && LeanRun.Run", "            FibPhase.Mark(2);\n            if (script != null && LeanRun.Run"),
    ("                var interpreter = new Interpreter(host, options: options);",
     "                var interpreter = new Interpreter(host, options: options);\n                FibPhase.Mark(3);"),
    ("                    module = text == null ? interpreter.Load(path) : interpreter.LoadText(text, path);",
     "                    module = text == null ? interpreter.Load(path) : interpreter.LoadText(text, path);\n                    FibPhase.Mark(4);"),
    ("                return interpreter.Run(module);",
     "                FibPhase.Mark(5);\n                int result = interpreter.Run(module);\n                FibPhase.Mark(10);\n                return result;"),
])
patch("KScript.Core/Runtime/Interpreter.cs", [
    ("                try { result = work(); }",
     "                try { FibPhase.Mark(7); result = work(); FibPhase.Mark(8); }"),
    ("            }, RunStackSize);\n            thread.Start();", "            }, RunStackSize);\n            FibPhase.Mark(6);\n            thread.Start();"),
    ("            thread.Join();\n            failure?.Throw();", "            thread.Join();\n            FibPhase.Mark(9);\n            failure?.Throw();"),
])
