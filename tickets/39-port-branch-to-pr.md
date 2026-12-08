# 39 — Port `branch_to_pr.py` to `jidota pr collect | open`

**Status:** done
**Depends on:** 05, 06, 07, 09, 10, 11
**Reference:** ARCHITECTURE.md §4 (BranchToPr/), §6 (Commands, Compatibility), §12 (Invariant 12);
features (decisions: `/jidota:branch-to-pr` is for branches made by hand)

## Goal

The branch-to-pr skill opens a draft PR from a branch made by hand through `jidota`, with the same
arguments, JSON output and exit codes as `branch_to_pr.py`.

## Job to do

```
jidota pr collect <source> <destination>
jidota pr open <source> <destination> --title "..." --body <file> [--dry-run]
```

1. **collect**: commits of the source missing from `origin/<destination>`, whether a push is needed,
   conflicts, an open PR of the same two branches; the tickets of those commits (subject
   `T<n> - <title> (<key>)`, a round of one, or a host squash of one), their spec, the spec's
   `(scope)` work items, the job files. Writes `context.json`, copies of the tickets and specs, in
   `.git/branch-to-pr/<source>/`, out of the working tree.
2. **open**: pushes the source branch only — never the destination, never with force — then opens
   the draft PR or updates the open one; on Azure DevOps links the `(scope)` work items.
3. Exit codes: 0 ok, 1 error, 2 nothing to propose (no commit, or a merge that changes nothing).
   JSON on stdout.
4. Uses the git, GitHub and Azure DevOps hosts of jidota (tickets 07, 09, 10) instead of importing
   `factory.py`.

> **Gap to settle**: the script finds a ticket "on the factory board, then in `specs/*/tickets/`,
> then as an issue of the `repo` of `~/.claude/spec-factory.json`". The board and that file are
> gone. Recommended order: the jobs of the jidota database (by commit subject), then
> `specs/*/tickets/`, then an issue of the issues repository of `config.json`.
>
> **Settled (2026-12-08)**: a lookup source that is missing is skipped, as the script skipped a
> missing `board.json` or `~/.claude/spec-factory.json`: with no `config.json`, neither the jobs of
> the database nor the issues repository are looked in; with a database that cannot be reached,
> its jobs are not. `collect` goes on (exit 0), and the `reason` of a subject left unresolved says
> which source was missing.
>
> **Settled (2026-12-08)**: Invariant 2 and §4 ("`Hosts/Git` pushes `factory/<job-id>` only") are
> about the job loop. `jidota pr open` pushes the source branch it is given, from the owner's
> working copy, through a method of `Hosts/Git` of its own — never the destination, never with
> force. The exception is recorded in ARCHITECTURE.md (§4 Privilege rules, Invariant 2).

## Automated tests

- `Category=Integration` (bare git origin, fake hosts): `collect` on a branch with two factory
  commits gives the JSON of the golden file recorded from `branch_to_pr.py`.
- `Category=Integration`: no commit ahead → exit 2.
- `Category=Integration`: `open` pushes only the source branch; a second `open` updates the PR.
- `Category=Unit`: `--dry-run` prints the push and the `gh` / `az` command and changes nothing.
- `Category=Unit`: ADO host links the scope work item ids.

## How to verify

On a test branch, `jidota pr collect <branch> main` then compare `context.json` with the one the
Python script writes.

## Acceptance criteria

- [x] Same arguments, JSON and exit codes as `branch_to_pr.py`
- [x] Only the source branch is pushed, never with force, never the destination
- [x] Work files stay under `.git/branch-to-pr/<source>/`
- [x] The ticket lookup order is the one chosen above
