# fetch_source.py parity set

Golden outputs of `Factory/skills/spec-factory/scripts/fetch_source.py`, recorded for ticket 36 before the script is
removed (ticket 42). `SpecFetchTests` runs `jidota spec fetch` on the same arguments and the same `az` / `gh` answers and
compares exit code, stdout, stderr and the bytes of `source.md`. Neither `az` nor `gh` is started, by the recording or by
the tests: the pipeline needs neither.

| Path | Holds |
|---|---|
| `cases.json` | The time of the run (`now`), each case (arguments, files present before the run, executables missing from `PATH`, and the `az` / `gh` calls the script makes, argv for argv, in order, with exit code, stdout and stderr), and the HTML inputs of `to_text` (`toText`) |
| `answers/` | The stdout of each `az` / `gh` call, after the JSON those commands print (`az boards work-item show --expand relations`, `az devops invoke … comments`, `gh issue view --json …`, `gh api …/sub_issues`); hand-written for a demo organisation `demo-org`, project `Demo Project`, repository `benkemt/demo-app` |
| `golden/<case>/result.json` | What the script returned: exit code, stdout, stderr (a path separator written `/`) |
| `golden/<case>/source.md` | The `source.md` it wrote, when it wrote one |
| `golden/to-text.json` | `[html, to_text(html)]` for each input of `toText` |
| `record.py` | The recorder |

The cases cover an ADO Feature by URL with a New child (read, its comments failing), an Active child, a parent, a related
item, a commit link and a hyperlink (listed only), and a child of the child (not even listed); an ADO item by `ado#<id>`;
a GitHub issue by URL with open and closed sub-issues, labels, comments and a body with `\r\n`; `gh#<n>` with `--root ./out/`;
`--force` over an existing folder; a failing `az`; `az` missing from `PATH`; an unknown source (exit 2); an existing folder
(exit 3). The `to_text` inputs cover what `html.parser` does on its edges: entities without `;`, raw-text elements,
unfinished tags and comments, and the text after the last tag dropped when it ends on an `&` reference that never closes.

## Recording again

From the repository root, while the script exists:

```
python tests/Jidota.Tests/Fixtures/parity/fetch/record.py Factory/skills/spec-factory/scripts/fetch_source.py
```

It loads the script, replaces `shutil.which`, `subprocess.run` and `datetime` inside it so that each call is answered from
`cases.json` (a call not listed, or in another order, stops the recording), runs `main()` in an empty temporary folder per
case, and rewrites `golden/`. Recorded with Python 3.14.4 on Windows.

Python writes `source.md` in text mode, so every `\n` becomes the OS line separator (a `\r\n` of a GitHub body becomes
`\r\r\n` on Windows). The golden file holds the text before that translation, the same on every OS; the tests expect it
with `Environment.NewLine`. `.gitattributes` keeps every file of this folder byte for byte (`core.autocrlf` would
otherwise rewrite the line endings).
