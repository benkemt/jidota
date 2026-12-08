#!/usr/bin/env python3
"""Record the outputs of publish_github.py on the cases of cases.json, as golden files (ticket 38).

Usage (from the repository root, while the Python script still exists — ticket 42 removes it):
    python tests/Jidota.Tests/Fixtures/parity/publish/record.py Factory/skills/spec-factory/scripts/publish_github.py

Each case runs main() of the script in an empty temporary folder holding specs/demo/: a copy of folders/<folder>, or of
the folder a previous case left ("from"), plus the files of the case. The script gets the --repo and --project of
cases.json, which jidota reads from config.json; ~/.claude/spec-factory.json is never read. gh is not started: each call
is answered here (issue numbers from "firstIssue", 101 by default; issue ids 4000000000 + number), and a call that starts
with the argv of a "failures" entry gets its exit code and stderr.

Writes golden/<case>/result.json — exit code, stdout, stderr, and every gh call made, in order: argv (the temporary
--body-file path written "<body-file>"), the body read from that file, and the answer given — and golden/<case>/files/,
the spec folder after the run.

Line endings: Python writes text with os.linesep. Bodies and files are recorded with "\n" (os.linesep undone), the same
on every OS.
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
from pathlib import Path

HERE = Path(__file__).resolve().parent
FOLDER = "specs/demo"


def load(script: Path):
    spec = importlib.util.spec_from_file_location("publish_github", script)
    module = importlib.util.module_from_spec(spec)
    sys.modules["publish_github"] = module
    spec.loader.exec_module(module)
    return module


def text(data: bytes) -> str:
    return data.decode("utf-8").replace(os.linesep, "\n")


def fake_gh(case: dict, repo: str, calls: list):
    missing = set(case.get("notOnPath", []))
    next_number = [case.get("firstIssue", 101)]

    def which(name):
        return None if name in missing else name

    def run(argv, **_):
        assert argv[0] == "gh", argv
        args = list(argv[1:])
        call = {"argv": args}
        if "--body-file" in args:
            i = args.index("--body-file") + 1
            call["body"] = text(Path(args[i]).read_bytes())
            args[i] = "<body-file>"
        exit_code, stdout, stderr = 0, "", ""
        failure = next((f for f in case.get("failures", []) if args[:len(f["argv"])] == f["argv"]), None)
        if failure:
            exit_code, stderr = failure["exit"], failure["stderr"]
        elif args[:2] == ["issue", "create"]:
            stdout = f"https://github.com/{repo}/issues/{next_number[0]}\n"
            next_number[0] += 1
        elif args[:2] == ["issue", "edit"]:
            stdout = f"https://github.com/{repo}/issues/{args[2]}\n"
        elif args[0] == "api" and "--jq" in args:
            stdout = f"{4000000000 + int(args[1].rsplit('/', 1)[1])}\n"
        elif args[0] == "api":
            stdout = '{"id":1,"number":1}\n'
        call.update({"exit": exit_code, "stdout": stdout, "stderr": stderr})
        calls.append(call)
        return subprocess.CompletedProcess(argv, exit_code, stdout, stderr)

    return which, run


def snapshot(folder: Path) -> dict[str, str]:
    return {p.relative_to(folder).as_posix(): text(p.read_bytes()) for p in sorted(folder.rglob("*")) if p.is_file()}


def run_case(module, cases: dict, case: dict, results: dict) -> tuple[dict, dict[str, str]]:
    calls: list = []
    module.shutil.which, module.subprocess.run = fake_gh(case, cases["repo"], calls)
    module.CONFIG = HERE / "no-such-spec-factory.json"

    cwd = os.getcwd()
    with tempfile.TemporaryDirectory() as work:
        folder = Path(work, FOLDER)
        if "folder" in case:
            shutil.copytree(HERE / "folders" / case["folder"], folder)
        elif "from" in case:
            for name, content in results[case["from"]].items():
                path = folder / name
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_bytes(content.encode("utf-8"))
        for name, content in case.get("files", {}).items():
            (folder / name).write_bytes(content.encode("utf-8"))
        out, err = io.StringIO(), io.StringIO()
        out.reconfigure = lambda **_: None  # main() reconfigures sys.stdout
        os.chdir(work)
        sys.argv = ["publish_github.py", *case["args"], "--repo", cases["repo"], "--project", cases["project"]]
        try:
            with redirect_stdout(out), redirect_stderr(err):
                try:
                    code = module.main()
                except SystemExit as e:  # argparse
                    code = e.code
        finally:
            os.chdir(cwd)
        files = snapshot(folder) if folder.exists() else {}
    # A path in a message has the separators of the OS: "/" in the golden file.
    result = {"exit": code, "stdout": out.getvalue(), "stderr": err.getvalue().replace(os.sep, "/"), "calls": calls}
    return result, files


def main() -> int:
    module = load(Path(sys.argv[1]))
    cases = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))
    golden = HERE / "golden"
    shutil.rmtree(golden, ignore_errors=True)
    results: dict[str, dict[str, str]] = {}
    for case in cases["cases"]:
        result, files = run_case(module, cases, case, results)
        results[case["name"]] = files
        target = golden / case["name"]
        target.mkdir(parents=True)
        (target / "result.json").write_bytes((json.dumps(result, indent=2, ensure_ascii=False) + "\n").encode("utf-8"))
        for name, content in files.items():
            path = target / "files" / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(content.encode("utf-8"))
        print(f"{case['name']}: exit {result['exit']}, {len(result['calls'])} gh calls")
    return 0


if __name__ == "__main__":
    sys.exit(main())
