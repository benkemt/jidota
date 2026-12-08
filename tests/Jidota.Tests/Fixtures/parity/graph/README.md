# ticket_graph.py parity set

Golden outputs of `Graph/PyGraph/ticket_graph.py` (the same file as the copy in
`Factory/skills/spec-factory/scripts/`), recorded for ticket 37. `SpecGraphTests` runs `jidota spec graph` on the same
arguments and folders and compares exit code, stdout and stderr. Python is not needed to run the tests.

| Path | Holds |
|---|---|
| `cases.json` | Each case: its name, the folder it runs in (`Graph` for the sample tickets, `fixture` for this folder) and its arguments |
| `tickets/` | Not in this folder: `Graph/tickets/` (T1–T5), linked here by `Jidota.Tests.csproj` at build time |
| `invalid/` | Ticket folders for the checks: a cycle, an unknown `depends_on`, a ticket depending on itself, a duplicate `id`, a file without yaml block, a block without `id`, different `start_branch`; and `human/`, a valid folder with a `[HUMAN]` ticket and touch warnings |
| `golden/<case>.json` | What the script returned: exit code, stdout, stderr |
| `record.py` | The recorder |

stdout and stderr are kept as text with `\n` line endings, and a path separator `\` (JSON `\\`) as `/`: the tests read
jidota's output the same way. For an argparse error (no folder, unknown option, `--merged` without value) only the exit
code (2) and the empty stdout are compared: the usage text is System.CommandLine's. A cycle is reported along the path
`graphlib` finds, which depends on `PYTHONHASHSEED`: the `cycle` case was run with 40 seeds and keeps every distinct
message (one, here); jidota's message must be one of them.

## Recording again

From the repository root, with Python 3.9+ and PyYAML:

```
python tests/Jidota.Tests/Fixtures/parity/graph/record.py Graph/PyGraph/ticket_graph.py
```

Recorded with Python 3.14.4 and PyYAML 6.0.3 on Windows.
