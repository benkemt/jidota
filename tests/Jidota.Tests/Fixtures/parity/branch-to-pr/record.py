#!/usr/bin/env python3
"""Record the output of `branch_to_pr.py collect` on the repository of repo.json, as golden files (ticket 39).

Usage (from the repository root, while the Python scripts still exist — ticket 42 removes them):
    python tests/Jidota.Tests/Fixtures/parity/branch-to-pr/record.py Factory/skills/branch-to-pr/scripts/branch_to_pr.py

Builds the repository of repo.json in a temporary folder — a bare origin whose path ends with github.com/<owner>/<repo>.git,
so that origin reads as a GitHub repository, and a working copy whose commits have a fixed author, committer and date, so
that their shas are the same on every run and in the tests — then runs main() of the script in the working copy with
`collect feature/export main`. git really runs; gh is answered from the "gh" list of repo.json (a call not listed stops
the recording). There is no factory board, and the GitHub repository of tickets is the "issuesRepository" of repo.json,
where the script would have read ~/.claude/spec-factory.json.

Writes golden/collect.json: the exit code, the JSON printed, the context.json written and the copies of the work folder,
with the temporary folder written "<root>".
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
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
ENV = {
    "GIT_AUTHOR_NAME": "Demo", "GIT_AUTHOR_EMAIL": "demo@example.com", "GIT_AUTHOR_DATE": "2026-12-08T10:00:00+00:00",
    "GIT_COMMITTER_NAME": "Demo", "GIT_COMMITTER_EMAIL": "demo@example.com", "GIT_COMMITTER_DATE": "2026-12-08T10:00:00+00:00",
}


def git(cwd: Path, *args: str) -> None:
    subprocess.run(["git", "-c", "commit.gpgsign=false", "-c", "core.autocrlf=false", *args], cwd=cwd, check=True,
                   env=dict(os.environ, **ENV), capture_output=True)


def build(root: Path, repo: dict) -> Path:
    origin, work = root / repo["origin"], root / "work"
    origin.mkdir(parents=True)
    git(root, "init", "-q", "--bare", "--initial-branch=main", str(origin))
    git(root, "init", "-q", "--initial-branch=main", str(work))
    git(work, "remote", "add", "origin", origin.as_posix())
    for step in repo["steps"]:
        for name, text in step.get("files", {}).items():
            path = work / name
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(text.encode("utf-8"))
        if "commit" in step:
            git(work, "add", "-A")
            git(work, "commit", "-q", "-m", step["commit"])
        if "git" in step:
            git(work, *step["git"])
    return work


def load(script: Path):
    spec = importlib.util.spec_from_file_location("branch_to_pr", script)
    module = importlib.util.module_from_spec(spec)
    sys.modules["branch_to_pr"] = module
    spec.loader.exec_module(module)
    return module


def main() -> int:
    module = load(Path(sys.argv[1]).resolve())
    repo = json.loads((HERE / "repo.json").read_text(encoding="utf-8"))
    answers = {tuple(a["argv"]): a for a in repo["gh"]}
    factory = module.factory
    real_run, real_which = subprocess.run, shutil.which

    def run(argv, *args, **kwargs):
        if Path(argv[0]).name != "gh":
            return real_run(argv, *args, **kwargs)
        answer = answers.get(tuple(argv[1:]))
        if answer is None:
            raise AssertionError(f"unexpected call: {argv}")
        return subprocess.CompletedProcess(argv, answer.get("exit", 0), answer.get("stdout", ""), answer.get("stderr", ""))

    factory.subprocess.run = run
    factory.shutil.which = lambda name: "gh" if name == "gh" else real_which(name)
    module.spec_factory_repo = lambda: repo["issuesRepository"]

    cwd = os.getcwd()
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        work = build(root, repo)
        out = io.StringIO()
        out.reconfigure = lambda **_: None  # main() reconfigures sys.stdout
        os.chdir(work)
        sys.argv = ["branch_to_pr.py", "collect", "feature/export", "main"]
        try:
            with redirect_stdout(out):
                code = module.main()
        finally:
            os.chdir(cwd)
        printed = json.loads(out.getvalue())
        folder = Path(printed["work_folder"])
        context = json.loads((folder / "context.json").read_text(encoding="utf-8"))
        copies = {p.name: p.read_bytes().decode("utf-8").replace(os.linesep, "\n")
                  for p in sorted(folder.iterdir()) if p.name != "context.json"}
        result = {"exit": code, "stdout": printed, "context": context, "copies": copies}
        text = json.dumps(result, indent=2, ensure_ascii=False).replace(root.as_posix(), "<root>")
    (HERE / "golden").mkdir(exist_ok=True)
    (HERE / "golden" / "collect.json").write_bytes((text + "\n").encode("utf-8"))
    print(f"collect: exit {code}, {len(printed.get('tickets', []))} tickets, {len(printed.get('unresolved', []))} unresolved")
    return 0


if __name__ == "__main__":
    sys.exit(main())
