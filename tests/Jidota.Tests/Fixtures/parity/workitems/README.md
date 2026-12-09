# Parity fixtures: `jidota workitems target | check` (ticket 40) and `create` (ticket 41)

Golden outputs of `Factory/skills/workitems/scripts/workitems.py`, recorded before the script is removed (ticket 42).
`WorkItemsParityTests` and `WorkItemsCreateTests` run `jidota workitems` on the same arguments, files and `git` / `az`
answers, and compare the exit code, the JSON on stdout, every `git` and `az` call (argv for argv), `target.json`,
`proposal.md`, and for `create` `created.json`, `links.json` and the value files. Neither `git` nor `az`
is started, by the recording or by the tests.

| Path | Holds |
|---|---|
| `cases.json` | The time of the run (`now`); the files of the working copy (`repo`: the document `AUDIT.md` and the code its items cite); the `target` cases (arguments, `origin` remote, in git or not, executables missing from `PATH`, and the `az` calls with their answer); the `check` cases (`plan`, the base plan, valid; each case changes it with `mutate` or gives `planText`); the HTML inputs of `to_text` (`toText`); the texts given to `json.loads` (`json`) |
| `answers/` | The standard output of each `az` call: hand-written after the Azure DevOps REST reference (`wit/workItemTypes`, `wit/workItemTypesField` with `$expand=allowedValues`, classification nodes, WIQL results) and the JSON `az` prints, for an organisation `demo-org`, project `Demo Project`. No Azure DevOps project is readable without an account, and the owner's organisation holds client work |
| `golden/target/<case>/result.json` | Exit code, stdout, the message of the Python error the script stopped on (`crash`), the calls made, `target.json` |
| `golden/check/<case>/plan.json` | The `plan.json` of the case, as the script read it |
| `golden/check/<case>/result.json` | Exit code, stdout, `crash`, the calls made, `proposal.md`, whether `checked.json` exists afterwards |
| `golden/create/<case>/plan.json` | The `plan.json` the create case starts from: the `plan` of `check` with the `mutate` of `create` (1 Epic, 2 Features, 3 Stories, 4 Tasks, a dependency between two new stories and one on the existing item 1205), or the case's own `mutate` |
| `golden/create/<case>/result.json` | Each step of the case in turn — a run (exit code, stdout, `crash`, the calls made, then `created.json` and `links.json` as they are), a file touched (`touch`: a line break appended) or removed (`delete`) — and at the end the files of `values/` |
| `golden/to-text.json` | `[html, to_text(html)]` |
| `golden/json.json` | For each text: `json.dumps` and `repr` of what `json.loads` gives, or its `JSONDecodeError` message |
| `record.py` | The recorder |

The git answers are the same for every case: `rev-parse --show-toplevel` gives the working copy (exit 128 outside git),
`rev-parse --git-common-dir` gives `.git`, `remote get-url origin` the `origin` of the case, `ls-files` the files of
`repo`. A check case starts from the `target.json` of the target case its `target` names (`agile-origin` by default).

The cases cover the Agile, Scrum and Basic processes (fields mapped or missing, required fields the skill does not fill,
integer and string allowed values), the project from the arguments, from an HTTPS or SSH origin, or unknown; an `az`
failure, `az` missing, a backlog query that fails; and in `check` every rule of `validate` with the message it gives, the
warnings, `--sample`, a repository that is not git, files missing or not JSON, and the plans on which the script stops on
a Python error (`crash`: jidota prints `{"error": <that message>}` and exits 1 there).

A create case starts from the `target.json` of `agile-origin`. `az boards work-item create` and `relation add` are answered by
a fake (`create_answer` of `record.py`, `WorkItemsHarness.CreateFake`): ids from `firstId` (2001) on, one per item created
across the steps of the case; the n-th create or relation call of a step listed in its `fail` gets the exit code, stderr
and stdout given there. The cases cover a whole plan in one call then its links, the base plan, an iteration without area,
`--dry-run` before and after a partial run, `--batch` 2, 0 and -3, a failure at the 4th item then its resumption, a parent
link or a dependency link that fails, answers without `id`, not JSON or blank, `az` missing, outside git, and the refusals:
a plan or a target changed since the check, no check, no plan, no target.

## What differs from the script

One plan is left out: an epic whose parent is a key whose own parent is that epic, with a dependency on an item below
them. `lineage()` of the script follows that parent chain for ever (it never returns); jidota stops at the first parent seen
twice and reports the broken parent rule (`WorkItemsTests`).

## The paths

The temporary folder is written `<root>`, and a path under it with `/` separators, so the files are the same on every OS.
Python writes its files in text mode, so every `\n` becomes the OS line separator: the golden texts hold the text before
that translation, and the tests expect it with `Environment.NewLine`. `.gitattributes` keeps every file of this folder byte
for byte.

## Re-recording

From the repository root, while the script exists:

```
python tests/Jidota.Tests/Fixtures/parity/workitems/record.py Factory/skills/workitems/scripts/workitems.py
```

Recorded with Python 3.14.4 on Windows.
