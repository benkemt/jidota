# Parity fixtures: `jidota pr collect` (ticket 39)

`golden/collect.json` is what `Factory/skills/branch-to-pr/scripts/branch_to_pr.py collect feature/export main` gave on the
repository of `repo.json`, recorded by `record.py`:

- `exit` — the exit code;
- `stdout` — the JSON printed;
- `context` — the `context.json` written to `.git/branch-to-pr/feature-export/`;
- `copies` — the ticket and spec copies written next to it.

The temporary folder is written `<root>`.

## The repository

`repo.json` lists the steps that build it. Both the recorder and `BranchToPrTests` replay these steps with a fixed author,
committer and date, so the commit shas are the same.

- **Origin** is a bare repository whose path ends with `github.com/benkemt/demo-app.git`, so it reads as a GitHub remote.
- **`feature/export`** is ahead of `origin/main`, and `origin/main` moved after it branched (a conflict on `README.md`). Its commits:
  - a local ticket commit (`specs/demo/tickets/T1.md`);
  - a review round commit of an issue ticket (`#103`), found in the issues repository;
  - a commit with no ticket subject;
  - a ticket subject that nothing answers to.
- **`gh`** is answered from the `gh` list of `repo.json`: the issue of the ticket, its spec and their sub-issues, and an open PR.

## What differs from the script

There is no factory board and no `~/.claude/spec-factory.json` any more (ticket 39). Their place is taken by:

- the jobs of the jidota database;
- the issues repository of `config.json`.

The recorder sets the script's issues repository to the `issuesRepository` of `repo.json`. When comparing, the test renames
two labels of the golden file:

| Golden file (script) | jidota |
|---|---|
| `found_by` `~/.claude/spec-factory.json repo` | `config.json issues repository` |
| `reason` `no board job, …` | `no jidota job, …` |

Everything else must match byte for byte.

## Re-recording

From the repository root, while the Python scripts exist (ticket 42 removes them):

```
python tests/Jidota.Tests/Fixtures/parity/branch-to-pr/record.py Factory/skills/branch-to-pr/scripts/branch_to_pr.py
```
