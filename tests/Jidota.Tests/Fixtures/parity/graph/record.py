#!/usr/bin/env python3
"""Record the outputs of ticket_graph.py on the cases of cases.json, as golden files (ticket 37).

Usage (from the repository root, with PyYAML):
    python tests/Jidota.Tests/Fixtures/parity/graph/record.py Graph/PyGraph/ticket_graph.py

Each case runs the script as a process, in the folder its "cwd" names ("Graph" for Graph/tickets, "fixture" for the
folders of invalid/ next to this file), with the arguments of the case. Writes golden/<case>.json: exit code, stdout,
stderr. stdout and stderr are read as text (line endings "\n"); a "\\" of a path is written "/".

A cycle is reported along the path graphlib finds, which depends on the iteration order of sets, so on PYTHONHASHSEED:
a case with "seeds" runs once per seed and keeps every distinct stderr, in "stderr" as a list.
"""
from __future__ import annotations

import json
import os
import subprocess
import sys
from pathlib import Path

HERE = Path(__file__).resolve().parent
REPO = HERE.parents[4]


def run(script: Path, case: dict, seed: int | None) -> dict:
    cwd = REPO / "Graph" if case["cwd"] == "Graph" else HERE
    env = dict(os.environ, PYTHONIOENCODING="utf-8")
    if seed is not None:
        env["PYTHONHASHSEED"] = str(seed)
    p = subprocess.run([sys.executable, str(script), *case["args"]], cwd=cwd, env=env, capture_output=True,
                       text=True, encoding="utf-8")
    clean = lambda s: s.replace("\\\\", "/").replace("\\", "/")
    return {"exit": p.returncode, "stdout": clean(p.stdout), "stderr": clean(p.stderr)}


def main() -> int:
    script = Path(sys.argv[1]).resolve()
    cases = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))
    golden = HERE / "golden"
    golden.mkdir(exist_ok=True)
    for old in golden.glob("*.json"):
        old.unlink()
    for case in cases:
        if "seeds" in case:
            results = [run(script, case, seed) for seed in range(case["seeds"])]
            assert len({(r["exit"], r["stdout"]) for r in results}) == 1, case["name"]
            result = dict(results[0], stderr=sorted({r["stderr"] for r in results}))
        else:
            result = run(script, case, None)
        text = json.dumps(result, indent=2, ensure_ascii=False) + "\n"
        (golden / f"{case['name']}.json").write_bytes(text.encode("utf-8"))
        alternatives = len(result["stderr"]) if isinstance(result["stderr"], list) else 1
        print(f"{case['name']}: exit {result['exit']}" + (f", {alternatives} stderr" if alternatives > 1 else ""))
    return 0


if __name__ == "__main__":
    sys.exit(main())
