#!/usr/bin/env python3
"""Record the outputs of workitems.py target, check (ticket 40) and create (ticket 41) on the cases of cases.json, as golden
files.

Usage (from the repository root, while the Python script still exists — ticket 42 removes it):
    python tests/Jidota.Tests/Fixtures/parity/workitems/record.py Factory/skills/workitems/scripts/workitems.py

Each case runs main() of the script in a temporary working copy holding the files of "repo" (no real git repository: git
and az are answered from cases.json and answers/, never started; a call not listed stops the recording), with the time
of "now". The git answers are the same for every case: `rev-parse --show-toplevel` gives the working copy (exit 128
for a case with "inGit": false), `rev-parse --git-common-dir` gives `.git`, `remote get-url origin` the "origin" of the
case (exit 2 without one), `ls-files` the files of "repo".

Writes:
- golden/target/<case>/result.json — exit code, stdout, the message of the Python error the script stopped on ("crash",
  nothing on stdout then), the calls made (argv), target.json when written;
- golden/check/<case>/plan.json — the plan.json of the case: the "plan" of "check" with the "mutate" operations of the
  case applied (or its "planText"), as the script would read it;
- golden/check/<case>/result.json — exit code, stdout, "crash", the calls made, proposal.md when written, whether checked.json
  exists afterwards. Each check case starts from the target.json of golden/target/<"target" of the case, else of
  "check">/, and from a checked.json when it has "checked": true;
- golden/create/<case>/plan.json — the plan.json the case starts from;
- golden/create/<case>/result.json — each step of the case in turn: for a run of main(), its exit code, stdout, "crash" and
  calls (paths under the temporary folder written "<root>"), then created.json and links.json as they are after it; at
  the end the files of values/ (name -> text). A create case starts from the plan of "check" with the "mutate" of
  "create" applied (or the case's own "mutate"), and the target.json of golden/target/<"target" of "check">/. A step is
  a run ("args"), a file of the work folder touched (a line break appended: "touch") or removed ("delete"). az boards
  work-item create and relation add are answered by the fake of create_answer: ids from "firstId" on, one per item
  created, in the order of the calls of the case; the n-th create or relation call of a step listed in its "fail" gets
  the exit, stderr and stdout given there;
- golden/to-text.json — [html, to_text(html)] for each input of "toText";
- golden/json.json — for each text of "json", what json.loads gives: json.dumps of the value and its repr, or the
  JSONDecodeError message.

The temporary folder is written "<root>", and a path under it with "/" separators, so the files are the same on every
OS. Python writes its files in text mode: on Windows every "\\n" becomes "\\r\\n"; the golden texts are before that.
"""
from __future__ import annotations

import copy
import importlib.util
import io
import json
import os
import re
import shutil
import subprocess
import sys
import tempfile
from contextlib import redirect_stdout
from pathlib import Path

HERE = Path(__file__).resolve().parent
CASES = json.loads((HERE / "cases.json").read_text(encoding="utf-8"))


def load(script: Path):
    spec = importlib.util.spec_from_file_location("workitems", script)
    module = importlib.util.module_from_spec(spec)
    sys.modules["workitems"] = module
    spec.loader.exec_module(module)
    return module


def normalize(text: str, root: Path) -> str:
    for form in (root.as_posix(), json.dumps(str(root))[1:-1], str(root)):
        text = text.replace(form, "<root>")
    return re.sub(r'<root>[^\s"]*', lambda m: m.group(0).replace("\\\\", "/").replace("\\", "/"), text)


def answers(case: dict, root: Path) -> dict:
    files = sorted(CASES["repo"])
    if case.get("inGit", True):
        top = {"stdout": f"{(root / 'work').as_posix()}\n"}
    else:
        top = {"exit": 128, "stderr": "fatal: not a git repository (or any of the parent directories): .git\n"}
    origin = case.get("origin")
    table = {
        ("git", "rev-parse", "--show-toplevel"): top,
        ("git", "rev-parse", "--git-common-dir"): {"stdout": ".git\n"},
        ("git", "remote", "get-url", "origin"): {"stdout": origin + "\n"} if origin else {"exit": 2, "stderr": "error: No such remote 'origin'\n"},
        ("git", "ls-files"): {"stdout": "".join(f + "\n" for f in files)},
    }
    for call in case.get("az", []):
        answer = {"exit": call.get("exit", 0), "stderr": call.get("stderr", "")}
        answer["stdout"] = (HERE / "answers" / call["stdout"]).read_text(encoding="utf-8") if "stdout" in call else ""
        table[tuple(call["argv"])] = answer
    return table


def create_answer(state: dict, step: dict, cmd: list) -> dict | None:
    """az boards work-item create / relation add of a create case: a new id per item, or the failure the step asks for."""
    if cmd[:4] == ["az", "boards", "work-item", "create"]:
        kind = "create"
    elif cmd[:5] == ["az", "boards", "work-item", "relation", "add"]:
        kind = "relation"
    else:
        return None
    state[kind] = state.get(kind, 0) + 1
    for fail in step.get("fail", []):
        if fail["call"] == kind and fail["n"] == state[kind]:
            return {"exit": fail.get("exit", 0), "stdout": fail.get("stdout", ""), "stderr": fail.get("stderr", "")}
    if kind == "relation":
        return {"stdout": json.dumps({"id": cmd[cmd.index("--id") + 1]}, indent=2) + "\n"}
    state["id"] = state["id"] + 1
    return {"stdout": json.dumps({"id": state["id"], "rev": 1}, indent=2) + "\n"}


def run_main(module, root: Path, case: dict, argv: list[str], fake=None) -> tuple[int, str, list, str | None]:
    factory = module.factory if hasattr(module, "factory") else sys.modules["factory"]
    table = answers(case, root)
    missing = set(case.get("missing", []))
    made = []

    def which(name):
        return None if name in missing else name

    def run(cmd, *args, **kwargs):
        made.append(list(cmd))
        answer = table.get(tuple(cmd))
        if answer is None and fake:
            answer = fake(list(cmd))
        if answer is None:
            raise AssertionError(f"{case['name']}: unexpected call {cmd}")
        return subprocess.CompletedProcess(cmd, answer.get("exit", 0), answer.get("stdout", ""), answer.get("stderr", ""))

    factory.shutil.which = which
    factory.subprocess.run = run
    module.now = lambda: CASES["now"]
    out = io.StringIO()
    out.reconfigure = lambda **_: None  # main() reconfigures sys.stdout
    cwd = os.getcwd()
    os.chdir(root / "work")
    sys.argv = ["workitems.py", *argv]
    crash = None
    try:
        with redirect_stdout(out):
            code = module.main()
    except AssertionError:
        raise
    except Exception as e:  # the script stops on a Python error: traceback on stderr, exit 1
        code, crash = 1, str(e)
    finally:
        os.chdir(cwd)
    return code, out.getvalue(), made, crash


def build(root: Path, extra: dict | None = None) -> Path:
    work = root / "work"
    for name, text in {**CASES["repo"], **(extra or {})}.items():
        path = work / name
        path.parent.mkdir(parents=True, exist_ok=True)
        path.write_bytes(text.encode("utf-8"))
    return work


def text_file(path: Path) -> str | None:
    return path.read_bytes().decode("utf-8").replace(os.linesep, "\n") if path.is_file() else None


def write(path: Path, data) -> None:
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes((json.dumps(data, indent=2, ensure_ascii=False) + "\n").encode("utf-8"))


def record_target(module) -> None:
    for case in CASES["target"]:
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            extra = {case["document"]: "# Gap analysis\n"} if "document" in case else {}
            work = build(root, extra)
            code, stdout, made, crash = run_main(module, root, case, ["target", *case["args"]])
            written = [p for p in work.rglob("target.json")]
            result = {"exit": code, "stdout": normalize(stdout, root), "crash": crash, "calls": made,
                      "target": normalize(text_file(written[0]), root) if written else None}
        write(HERE / "golden" / "target" / case["name"] / "result.json", result)
        print(f"target {case['name']}: exit {code}")


def resolve(items: list, step):
    if isinstance(step, str) and step.startswith("@"):
        return next(i for i, it in enumerate(items) if isinstance(it, dict) and it.get("key") == step[1:])
    return step


def mutate(plan: dict, operations: list) -> dict:
    plan = copy.deepcopy(plan)
    for op, path, *value in operations:
        node = plan
        steps = list(path)
        if isinstance(steps[0], str) and steps[0].startswith("@"):
            node, steps = plan["items"], [resolve(plan["items"], steps[0])] + steps[1:]
        for step in steps[:-1]:
            node = node[step]
        last = steps[-1]
        if op == "set":
            node[last] = value[0]
        elif op == "del":
            del node[last]
        else:
            node[last].append(value[0])
    return plan


def record_check(module) -> None:
    check = CASES["check"]
    for case in check["cases"]:
        name = case["name"]
        source = HERE / "golden" / "target" / case.get("target", check["target"]) / "result.json"
        golden_target = json.loads(source.read_text(encoding="utf-8"))["target"]
        if "planText" in case:
            plan_bytes = case["planText"].encode("utf-8")
        else:
            plan_bytes = (json.dumps(mutate(check["plan"], case.get("mutate", [])), indent=2, ensure_ascii=False) + "\n").encode("utf-8")
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            work = build(root)
            folder = work / (".git/workitems" if case.get("inGit", True) else ".workitems") / "audit"
            folder.mkdir(parents=True)
            if not case.get("noTarget"):
                (folder / "target.json").write_bytes(golden_target.replace("<root>", root.as_posix()).encode("utf-8"))
            if not case.get("noPlan"):
                (folder / "plan.json").write_bytes(plan_bytes)
            if case.get("checked"):
                (folder / "checked.json").write_bytes(b"{}\n")
            code, stdout, made, crash = run_main(module, root, case, ["check", "AUDIT.md", *case.get("args", [])])
            proposal = text_file(folder / "proposal.md")
            result = {"exit": code, "stdout": normalize(stdout, root), "crash": crash, "calls": made, "proposal": proposal,
                      "checked": (folder / "checked.json").is_file()}
        out = HERE / "golden" / "check" / name
        out.mkdir(parents=True, exist_ok=True)
        if not case.get("noPlan"):
            (out / "plan.json").write_bytes(plan_bytes)
        write(out / "result.json", result)
        print(f"check {name}: exit {code}")


def record_create(module) -> None:
    check, create = CASES["check"], CASES["create"]
    golden_target = json.loads((HERE / "golden" / "target" / check["target"] / "result.json").read_text(encoding="utf-8"))["target"]
    for case in create["cases"]:
        name = case["name"]
        plan = mutate(check["plan"], case.get("mutate", create["mutate"]))
        with tempfile.TemporaryDirectory() as temp:
            root = Path(temp).resolve()
            work = build(root)
            folder = work / (".git/workitems" if case.get("inGit", True) else ".workitems") / "audit"
            folder.mkdir(parents=True)
            (folder / "target.json").write_bytes(golden_target.replace("<root>", root.as_posix()).encode("utf-8"))
            plan_bytes = (json.dumps(plan, indent=2, ensure_ascii=False) + "\n").encode("utf-8")
            (folder / "plan.json").write_bytes(plan_bytes)
            state = {"id": create["firstId"] - 1}
            steps = []
            for step in case["steps"]:
                if "touch" in step:
                    with open(folder / step["touch"], "ab") as f:
                        f.write(b"\n")
                    steps.append({"touch": step["touch"]})
                    continue
                if "delete" in step:
                    (folder / step["delete"]).unlink()
                    steps.append({"delete": step["delete"]})
                    continue
                counts = {"id": state["id"]}
                code, stdout, made, crash = run_main(module, root, case, step["args"],
                                                     lambda cmd: create_answer(counts, step, cmd))
                state["id"] = counts["id"]
                created, links = text_file(folder / "created.json"), text_file(folder / "links.json")
                steps.append({"args": step["args"], "exit": code, "stdout": normalize(stdout, root), "crash": crash,
                              "calls": [[normalize(a, root) for a in call] for call in made],
                              "created": normalize(created, root) if created is not None else None,
                              "links": normalize(links, root) if links is not None else None})
            values = folder / "values"
            files = {p.name: text_file(p) for p in sorted(values.iterdir())} if values.is_dir() else None
        (HERE / "golden" / "create" / name).mkdir(parents=True, exist_ok=True)
        (HERE / "golden" / "create" / name / "plan.json").write_bytes(plan_bytes)
        write(HERE / "golden" / "create" / name / "result.json", {"steps": steps, "values": files})
        print(f"create {name}: exit {[s.get('exit') for s in steps if 'exit' in s]}")


def record_texts(module) -> None:
    write(HERE / "golden" / "to-text.json", [[html, module.to_text(html)] for html in CASES["toText"]])
    rows = []
    for text in CASES["json"]:
        try:
            value = json.loads(text)
            rows.append({"text": text, "dumps": json.dumps(value, indent=2, ensure_ascii=False), "repr": repr(value)})
        except json.JSONDecodeError as e:
            rows.append({"text": text, "error": str(e)})
    write(HERE / "golden" / "json.json", rows)


def main() -> int:
    module = load(Path(sys.argv[1]).resolve())
    shutil.rmtree(HERE / "golden", ignore_errors=True)
    record_target(module)
    record_check(module)
    record_create(module)
    record_texts(module)
    return 0


if __name__ == "__main__":
    sys.exit(main())
