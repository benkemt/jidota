#!/usr/bin/env python3
"""Record the outputs of fetch_source.py on the answer set of cases.json, as golden files (ticket 36).

Usage (from the repository root, while the Python script still exists — ticket 42 removes it):
    python tests/Jidota.Tests/Fixtures/parity/fetch/record.py Factory/skills/spec-factory/scripts/fetch_source.py

Each case runs main() of the script in an empty temporary folder, with the files of the case, the time
of cases.json, and az / gh answered from answers/ instead of being started. Writes golden/<case>/:
source.md (when the script wrote one) and result.json (exit code, stdout, stderr); then golden/to-text.json,
the text to_text gives for each HTML of the toText list.

Line endings: Python writes text with os.linesep, so on Windows every "\n" of the content becomes "\r\n".
The golden source.md holds the content before that translation (it is undone here), the same on every OS.
"""
from __future__ import annotations

import importlib.util
import io
import json
import os
import shutil
import subprocess
import sys
import tempfile
from contextlib import redirect_stderr, redirect_stdout
from datetime import datetime
from pathlib import Path

HERE = Path(__file__).resolve().parent


def load(script: Path):
    spec = importlib.util.spec_from_file_location("fetch_source", script)
    module = importlib.util.module_from_spec(spec)
    sys.modules["fetch_source"] = module  # dataclasses look the module up
    spec.loader.exec_module(module)
    return module


def run_case(module, case: dict, now: datetime) -> tuple[dict, bytes | None]:
    calls = list(case["calls"])
    missing = set(case.get("notOnPath", []))

    def which(name):
        return None if name in missing else name

    def run(argv, **_):
        if not calls:
            raise AssertionError(f"{case['name']}: unexpected call {argv}")
        call = calls.pop(0)
        if call["argv"] != list(argv):
            raise AssertionError(f"{case['name']}: expected {call['argv']}, got {list(argv)}")
        stdout = (HERE / "answers" / call["stdout"]).read_text(encoding="utf-8") if "stdout" in call else call.get("text", "")
        return subprocess.CompletedProcess(argv, call.get("exit", 0), stdout, call.get("stderr", ""))

    class FrozenTime(datetime):
        @classmethod
        def now(cls, tz=None):
            return now.astimezone(tz)

    module.shutil.which = which
    module.subprocess.run = run
    module.datetime = FrozenTime

    cwd = os.getcwd()
    with tempfile.TemporaryDirectory() as work:
        for name, text in case.get("files", {}).items():
            path = Path(work, name)
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(text.encode("utf-8"))
        out, err = io.StringIO(), io.StringIO()
        os.chdir(work)
        sys.argv = ["fetch_source.py", *case["args"]]
        try:
            # main() reconfigures sys.stdout; a StringIO has no reconfigure.
            out.reconfigure = lambda **_: None
            with redirect_stdout(out), redirect_stderr(err):
                try:
                    code = module.main()
                except SystemExit as e:  # argparse
                    code = e.code
        finally:
            os.chdir(cwd)
        if calls:
            raise AssertionError(f"{case['name']}: calls not made: {calls}")
        written = None
        if code == 0:
            folder = Path(work, out.getvalue().strip())
            data = (folder / "source.md").read_bytes()
            written = data.replace(os.linesep.encode(), b"\n") if os.linesep != "\n" else data
        # A path in a message has the separators of the OS: "/" in the golden file.
        result = {"exit": code, "stdout": out.getvalue(), "stderr": err.getvalue().replace(os.sep, "/")}
        return result, written


def main() -> int:
    module = load(Path(sys.argv[1]))
    cases = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))
    now = datetime.fromisoformat(cases["now"])
    golden = HERE / "golden"
    shutil.rmtree(golden, ignore_errors=True)
    for case in cases["cases"]:
        result, written = run_case(module, case, now)
        folder = golden / case["name"]
        folder.mkdir(parents=True)
        (folder / "result.json").write_bytes((json.dumps(result, indent=2, ensure_ascii=False) + "\n").encode("utf-8"))
        if written is not None:
            (folder / "source.md").write_bytes(written)
        print(f"{case['name']}: exit {result['exit']}")
    # to_text alone, on the HTML edge cases of cases.json: [input, output] pairs.
    pairs = [[html, module.to_text(html)] for html in cases["toText"]]
    (golden / "to-text.json").write_bytes((json.dumps(pairs, indent=2, ensure_ascii=True) + "\n").encode("utf-8"))
    print(f"to-text: {len(pairs)} inputs")
    return 0


if __name__ == "__main__":
    sys.exit(main())
