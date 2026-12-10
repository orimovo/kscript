"""Insert a test-only opt-in into the temporary release checkout; normal and inheritance use one binary."""
import json
from pathlib import Path
import sys

library = json.dumps(str(Path(sys.argv[1]).resolve()))
p = Path("KScript.Core/Runtime/WorkerQosProbe.cs")
p.write_text("using System.Runtime.InteropServices;\nnamespace KScript.Runtime;\ninternal static class WorkerQosProbe\n{\n" +
    "".join(f'    [DllImport({library}, EntryPoint="{entry}")] internal static extern {signature};\n'
            for entry, signature in (("ks_parent_qos","int Parent()"),("ks_begin_worker","void Begin(int parent)"),
                                     ("ks_end_worker","void End(int parent)"))) + "}\n")
p = Path("KScript.Core/Runtime/Interpreter.cs")
s = p.read_text()
for a,b in [
    ("            var queue = new System.Collections.Concurrent.BlockingCollection<Action>();",
     "            int parentQos = WorkerQosProbe.Parent();\n            var queue = new System.Collections.Concurrent.BlockingCollection<Action>();"),
    ("                onRunThread = true;\n                startingThread = queue;",
     "                WorkerQosProbe.Begin(parentQos);\n                onRunThread = true;\n                startingThread = queue;"),
    ("                    onRunThread = false;\n                    startingThread = null;",
     "                    WorkerQosProbe.End(parentQos);\n                    onRunThread = false;\n                    startingThread = null;")]:
    if s.count(a) != 1: raise ValueError(f"expected one worker anchor: {a}")
    s=s.replace(a,b)
p.write_text(s)
