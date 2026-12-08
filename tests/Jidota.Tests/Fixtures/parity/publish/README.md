# publish_github.py parity set

Golden outputs of `Factory/skills/spec-factory/scripts/publish_github.py`, recorded for ticket 38 before the script is
removed (ticket 42). `SpecPublishTests` runs `jidota spec publish` on the same folders and arguments, answers `gh` with
the answers of the golden run, and compares exit code, stdout, stderr, every `gh` call (argv and the body sent through
`--body-file`) and the files of the spec folder after the run. `gh` is never started, by the recording or by the tests.

| Path | Holds |
|---|---|
| `cases.json` | The destination (`repo`, `project`) and each case: the folder it starts from (`folder`: one of `folders/`; `from`: the folder a previous case left), files added to it, the arguments, the first issue number GitHub gives (`firstIssue`, 101 by default), `gh` calls that fail (`failures`: an argv prefix, exit code and stderr), executables missing from `PATH` |
| `folders/` | Spec folders: `demo` (a spec with two ADO scope items, tickets `T1`, `T2`, `T10` — sorted T1, T2, T10 — titled with `—`, `–` and `-`, `T10.md` with CRLF line endings and no `parent_spec` line), `mixed-scope` (ADO, GitHub URL, `#n` and plain scope items), and the invalid ones: no scope item, no `spec.md`, no ticket, a ticket without `id`, a duplicate `id`, a ticket or a spec without `# title` |
| `golden/<case>/result.json` | What the script did: exit code, stdout, stderr (a path separator written `/`), and its `gh` calls in order, with the answer each got |
| `golden/<case>/files/` | The spec folder after the run (`published.json`, `spec.md`, `tickets/`) |
| `record.py` | The recorder |

The script got `--repo` and `--project` from `cases.json`; jidota takes them from `config.json` (ARCHITECTURE.md §6
Compatibility), which the tests write to a temporary data folder. The cases cover a full publication, a dry run before
and after a partial one, `--target` with and without a folder, a second run over a published folder (only the spec body
is edited), an issue creation failing after ticket 2 then the run that creates only the missing ticket, a sub-issue link
failing then the run that links it without creating the issue again, `Content already exists in this project` (not an
error), a Project add without the `project` scope (with the `gh auth refresh` hint), a `published.json` of another
repository, `gh` missing from `PATH`, the scope grouping of the title, and every invalid folder (exit 2).

## Recording again

From the repository root, while the script exists:

```
python tests/Jidota.Tests/Fixtures/parity/publish/record.py Factory/skills/spec-factory/scripts/publish_github.py
```

It loads the script, replaces `shutil.which` and `subprocess.run` inside it so that each `gh` call is answered by the
recorder (issue URLs `https://github.com/<repo>/issues/<n>`, issue ids `4000000000 + n`), points `CONFIG` at a file that
does not exist, runs `main()` in an empty temporary folder per case, and rewrites `golden/`. Recorded with Python 3.14.4
on Windows.

Python writes the files and the body file in text mode, so every `\n` becomes the OS line separator. The golden files
hold the text with `\n`, the same on every OS: the tests compare the files with `\n` line endings, expect each body with
`Environment.NewLine`, and check that the files jidota rewrites use `Environment.NewLine`. `.gitattributes` keeps every
file of this folder byte for byte (`core.autocrlf` would otherwise rewrite `T10.md`).
