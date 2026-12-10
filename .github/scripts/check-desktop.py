"""Compile a standalone window and verify that its UI event loop runs on this host."""

from pathlib import Path
import os
import subprocess
import sys
import tempfile


def main(cli, runtime, target):
    with tempfile.TemporaryDirectory(prefix="kscript-desktop-") as temp:
        root = Path(temp)
        project = root / "project"
        project.mkdir()
        script = project / "Smoke.kscript"
        script.write_text("""import KScript.UI
import KScript.IO

Window(title: 'KScript desktop smoke') {
  fn finish() {
    @write($env.KSCRIPT_DESKTOP_RESULT, 'ticked')
    @close_window()
  }
  Text "Desktop smoke"
  Timer(every: 100ms, on_tick: @finish())
}
""", encoding="utf-8")
        out = root / "dist"
        subprocess.run([cli, "compile", str(script), "--runtime", runtime,
                        "--out", str(out), "--name", "Smoke"], check=True)
        program = out / target / "Smoke"
        if sys.platform == "darwin":
            program = out / target / "Smoke.app" / "Contents" / "MacOS" / "Smoke"
        elif sys.platform == "win32":
            program = program.with_suffix(".exe")

        marker = root / "result"
        env = dict(os.environ, KSCRIPT_DESKTOP_RESULT=str(marker),
                   DOTNET_BUNDLE_EXTRACT_BASE_DIR=str(root / "extract"))
        subprocess.run([program], cwd=root, env=env, check=True, timeout=60)
        if marker.read_text(encoding="utf-8") != "ticked":
            raise SystemExit("Compiled desktop app did not finish its timer handler")
        print(f"{target} compiled desktop app opened, handled a timer and closed")


if __name__ == "__main__":
    main(*sys.argv[1:])
