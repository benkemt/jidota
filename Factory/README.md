# JidoTa: the `jidota` tool and its plugin

JidoTa has two halves:

- the **spec factory**, upstream: an interactive Claude Code skill that turns a work item into a
  spec and child tickets, published as GitHub issues in a GitHub Project;
- the **code factory**, downstream: the `jidota` tool, which picks up the Ready tickets of that
  Project and turns each into tested, reviewed code, delivered as a draft pull request.

This folder is the Claude Code plugin `jidota`: the agents and the interactive skills
(`/jidota:spec-factory`, `/jidota:branch-to-pr`, `/jidota:workitems`). It is packaged inside the
`jidota` tool, which reads the agent files from there for every agent run. The skills call `jidota`
subcommands: no Python is needed. The design is in [ARCHITECTURE.md](../ARCHITECTURE.md).

## Install and start `jidota`

`jidota` is a .NET tool (.NET 10 SDK). Pack it from this repository and install it globally, so the
skills find `jidota` on the `PATH`:

```powershell
cd D:\Source\Repos\jidota
dotnet pack src/Jidota -o out
dotnet tool install --global --add-source out jidota
```

Set it up once per machine:

```powershell
jidota init
```

`jidota init` checks the prerequisites (`claude` signed in, `gh` signed in with the `project`
scope, `az` with the `azure-devops` extension, `git`, Docker running) and says how to fix a missing
one. It asks for the GitHub Project of the specs and tickets (`owner/number`) and the GitHub
repository of their issues (`owner/repo`), adds the In Review and Needs human Status options to the
Project, writes `config.json`, creates or reuses the PostgreSQL container and creates its tables.
Running it again keeps the earlier answers as defaults and changes nothing else.

Then start it, and find the dashboard:

```powershell
jidota start     # runs in the background and gives the terminal back
jidota status    # running or not, paused or not, running jobs, free slots, last poll, dashboard URL
jidota stop      # no new run starts; the runs in progress finish; then it exits
```

Open the dashboard URL that `jidota status` prints: it carries the access token once. The instance
keeps running after the terminal is closed; jobs carry on at their next step after a stop, a crash
or a reboot.

## Spec factory

Open Claude Code at the root of the repository whose code the work item changes, with the plugin
loaded for the session:

```powershell
cd D:\Source\Repos\<target-repo>
claude --plugin-dir D:\Source\Repos\jidota\Factory
```

Then:

```
/jidota:spec-factory ado#886
/jidota:spec-factory https://github.com/<owner>/<repo>/issues/12
```

The agents read the code of that repository, wherever it is hosted (Azure DevOps Repos or GitHub).

### Where the spec and tickets go

They are always GitHub issues: the spec is one issue, each ticket is a sub-issue of it. The
destination is the one of the `jidota` configuration: the issues repository and the GitHub Project
given to `jidota init`. The skill takes no destination argument, and stops with an error when
`jidota init` has not run on the machine.

The run shows the destination before reading the source and asks before creating anything.
Each spec and ticket carries `code_repo` (the code repository's remote URL) and `base_commit`, so
an agent reading the issue knows which repository and commit its `path:line` references point to.

The working files (`specs/<slug>/`) are written in the code repository. To keep them out of its
commits without touching its `.gitignore`, add `specs/` to `.git/info/exclude`.

### The loop

The `/jidota:spec-factory` skill turns the Claude Code session that runs it into the orchestrator.
It is the only part that talks to the user; two agents do the reading and the writing.

| Step | Who | Output in `specs/<slug>/` |
|---|---|---|
| 1. Read the item and its direct children in state New (ADO) or open (GitHub) | `jidota spec fetch` | `source.md` |
| 2. Read the repository, sort the open choices, draft at most five questions | `jidota:spec-writer` (opus) | `research.md` |
| 3. Ask the questions in one round | orchestrator | `answers.md` |
| 4. Write the spec, run its readiness check | `jidota:spec-writer` (opus) | `spec.md` |
| 5. **The user approves the spec** or sends remarks back | orchestrator | |
| 6. Cut the spec into tickets, map each AC to a ticket | `jidota:ticket-writer` (opus) | `tickets/T<n>.md`, `plan.md` |
| 7. Check the graph (`jidota spec graph`) and AC coverage | orchestrator | |
| 8. **The user approves publication**: spec issue + one sub-issue per ticket, added to the Project | `jidota spec publish` | `published.json` |

`slug` is `ado-<id>` or `gh-<number>`. A second run on the same source resumes at the first missing
file. `published.json` records the issues created, so a run after a partial failure creates only
what is missing and a published source is not published twice; it is not a destination.

Ticket files keep the frame of the [ticket graph](../Graph/README.md) (`# T<n> — title`, first yaml
block with `id`, `depends_on`, `start_branch`, `touches`), so the same folder is both the
publication input and the input of the graph check.

### Prerequisites

- `jidota` installed and `jidota init` run (above).
- `gh` authenticated with issue write access on the issues repository, and the `project` scope.
- For ADO: `az` with the `azure-devops` extension, logged in. `ado#<id>` uses
  `az devops configure --defaults`; a full work item URL sets the organization itself.

### What it does not do yet

- Publish to Linear or to Azure DevOps: specs and tickets go to GitHub only.
- Turn `depends_on` into GitHub "blocked by" relations: dependencies live in each ticket's yaml.
- Write anything on the source work item: the link source → spec exists only in the spec's `sources`.
- Read grandchildren: an Epic gives its Features, not their Stories.
- Review the spec with a second agent before the human does.

## Factory

The code factory is the `jidota` tool itself, running in the background after `jidota start`. It
polls the GitHub Project, starts a job for each Ready ticket whose dependencies are Done, and drives
each job through build, review, rework and approval. Every agent is its own `claude -p` process,
with the instructions of its agent file; every run is recorded (tokens, cost, turns, durations,
tool calls, starting commit, masked raw output). A job is always one ticket, and every job knows its
spec. Every job is delivered as a draft pull request: `jidota` never merges.

Only published tickets run: a ticket must be an issue in the Project. A human moves it to Ready;
from then on, `jidota` writes its Status until the job ends.

### The agents

| Agent | Role |
|---|---|
| [`agents/builder.md`](agents/builder.md) | Passes 0–5: frame, baseline, red tests, implementation, counter-checks, commit and report |
| [`agents/security-reviewer.md`](agents/security-reviewer.md) | Injection, secrets, authz, unsafe input, risky dependencies, in the diff only |
| [`agents/code-reviewer.md`](agents/code-reviewer.md) | Correctness against Contracts and AC, test quality, scope; re-runs How to check |
| [`agents/approver.md`](agents/approver.md) | APPROVE or ESCALATE from the job's files and the diff stat |

`jidota` builds each agent's instructions from the body of its agent file, and takes `--model` and
`--tools` from its front matter. No plugin is loaded for an agent run, and the code repository's
own `.claude/` settings, hooks and MCP servers are not loaded either.

### The loop

| Stage | `jidota` does | Project Status | Next |
|---|---|---|---|
| created | fetches the clone; worktree from `origin/<start_branch>` on branch `factory/<job-id>`; writes `spec.md` | In Progress | build |
| build | starts `jidota:builder`; reads the first line of `build.md` | In Progress | `STATUS: DONE` → review; `STATUS: BLOCKED` → blocked |
| review | starts every reviewer at once, waits for all | In Progress | all `PASS` → approve; any `CHANGES` with rework rounds left → rework; otherwise needs-human |
| rework | resumes the builder session with the round's reviews | In Progress | review |
| approve | starts `jidota:approver`; reads the first line of `decision.md` | In Progress | `APPROVE` → pr; `ESCALATE` → pr with the reasons on top, then needs-human |
| pr | pushes `factory/<job-id>`; opens or updates the draft PR; links the `(scope)` work items on an Azure DevOps host | In Review | PR merged → done; PR closed → needs-human |
| blocked, needs-human | waits for a human action | Needs human | approve → pr; rework → rework |
| done | the ticket is Done; the spec is Done when all its tickets are | Done | |
| cancelled | stops the run, closes the draft PR, removes the worktree unless it has uncommitted changes, keeps the branch | Todo | |

The routing of a job never depends on what a model answers, only on the first line of the file the
agent wrote. The human's merge of the PR is the approval: `jidota` then sets the ticket to Done.

The host of a PR comes from the clone's `origin`: GitHub (`gh`) or Azure DevOps Repos (`az repos`).
The PR description is built from the job files: ticket and spec, the Proof table and test counts,
the review verdicts, and the decision. A rework after the PR is open adds commits to the same branch
and updates the same PR. Marking the PR ready, approving and completing it stay human.

Every commit of a ticket and the PR title use one subject: `T<n> - <ticket title> (<key>)`.

### Parallel jobs

| Rule | How |
|---|---|
| One worktree per job | `<data>/jidota/worktrees/<job-id>/`, on branch `factory/<job-id>`. The builder and the reviewers work only there. |
| A limit | Running jobs (created, build, review, rework, approve) never exceed the parallel-jobs limit, across all repositories. Jobs at pr, needs-human or blocked take no slot. |
| Never two open jobs on the same file | A ticket waits while its `touches` overlap those of an open job of the same repository (a path ending with `/` covers what is under it). A ticket with no `touches` runs alone in its repository. |
| One instance | One `jidota` instance per machine; it refuses to start when another one runs. |

A ticket that cannot start yet stays Ready, and starts at a later poll. Agents never use `git
stash`: the stash is shared by every worktree of a clone.

### Commands

| Command | Effect |
|---|---|
| `jidota run <ticket \| spec>` | Starts now what the poller would start: the ticket, or each ticket of the spec, that is Ready with its dependencies Done, within the touches and the free slots |
| `jidota approve <job>` | Accepts a needs-human job as it is: its draft PR is opened or updated |
| `jidota rework <job> <note>` | Sends a needs-human, blocked or pr job back to the builder with the note, then runs a full review round; resets the rework count |
| `jidota cancel <job>` | Stops its run, closes its draft PR, removes its worktree unless it has uncommitted changes; keeps its branch; the ticket goes back to Todo |
| `jidota resume` | Ends a pause on quota or auth (after a new `claude` sign-in for auth) |
| `jidota clean` | Removes the worktrees of done and cancelled jobs; one with uncommitted changes is kept and reported with the reason |

`run`, `approve`, `rework`, `cancel`, `resume` and `stop` talk to the running instance. The
dashboard calls the same actions.

| Exit | Meaning |
|---|---|
| 0 | ok |
| 1 | error (message on stderr) |
| 2 | `[HUMAN]` ticket |
| 3 | open job, wrong stage, or a run is active |
| 4 | not eligible: not Ready, or a dependency not Done |
| 5 | busy: touches overlap or no free slot |
| 6 | no running instance |

### Dashboard

The URL comes from `jidota status`. It listens on `127.0.0.1` only. It shows the jobs and their
stage, what waits for a human (with the approve, rework and cancel actions), what each work item
cost (per ticket, job and agent, and over time), and the replay of each agent run, step by step.

### Configuration and files

`jidota init` writes `<data>/jidota/config.json` (`<data>`: `%LOCALAPPDATA%` on Windows,
`$XDG_DATA_HOME` or `~/.local/share` on Linux). Besides the Project and the issues repository, it holds the loop
settings, with these defaults:

| Setting | Default |
|---|---|
| `pollIntervalMinutes` | 5 |
| `parallelJobs` | 3 |
| `reviewers` | `security`, `code` |
| `maxReworkRounds` | 2 |
| `runDurationMinutes` | 60 |
| `runBudgetUsd` | 10 |
| `apiPort` | 7341 |
| `repos` | per code repository (`github.com/owner/name`), the build and test commands its agents may run (`allowedCommands`); none by default |

```
<data>/jidota/
  config.json             the one configuration
  secrets.json            PostgreSQL password (DPAPI on Windows, owner-only on Linux)
  clones/<host>/<repo>/   one clone per code repository, fetched before each job
  worktrees/<job-id>/     one worktree per job
  jobs/<job-id>/          spec.md, build.md, round-<n>/review-<name>.md, decision.md
```

Runs, jobs, review rounds and PRs are in PostgreSQL, in the Docker container `jidota init` created.

### Prerequisites

- .NET 10 SDK, to install the tool.
- Docker running, for PostgreSQL.
- `claude` signed in.
- `gh` signed in with the `project` scope (`gh auth login -s project`).
- For code repositories on Azure DevOps Repos: `az` with the `azure-devops` extension, logged in
  with the right to create pull requests.
- The owner's git credentials can clone and push the code repositories.

### What it does not do yet

- Merge, approve or mark a PR ready, or push a start branch: those stay human.
- Run local or unpublished tickets: a ticket must be an issue in the Project.
- Comment on the ticket's issue: results, cost and time are on the dashboard.
- Detect a PR that conflicts with its start branch: the host shows it; a human asks for a rework.
- Run specs that span several code repositories: a spec has one `code_repo`.
- Pick tickets by assignee or label.

## Branch to PR

The `/jidota:branch-to-pr` skill opens a draft pull request from a source branch into a destination
branch, with a description in a fixed model: What, How, Proof, Not in this PR. It is for branches
made by hand: the PR of a job is built by `jidota` from the job files.

```
/jidota:branch-to-pr feature/iis-headers dev
/jidota:branch-to-pr feature/iis-headers dev --title "Remove the Server header"
```

| Step | Who |
|---|---|
| 1. Commits of the source missing from `origin/<destination>`, push needed or not, conflicts, open PR of the same branches | `jidota pr collect` |
| 2. Tickets of those commits: subject `T<n> - <title> (<key>)` (a round or a host squash of one too), found among the jobs of `jidota`, then in `specs/*/tickets/`, then as an issue of the issues repository of the `jidota` configuration; their spec, the spec's `(scope)` ADO work items, the job files | `jidota pr collect` |
| 3. Read the diff, the tickets and `build.md`, write the description | the session |
| 4. **The user approves** the title and the description | the session |
| 5. Push the source branch, open the draft PR (or update the open one), link the ADO scope work items (Azure DevOps host) | `jidota pr open` |

Without a ticket, only what the diff shows is written: no acceptance criteria, no test counts, no
"Not in this PR". The skill never runs the build or the tests: every number comes from a recorded
run (`build.md` of a job). It pushes the source branch only, never with force, never the
destination, and never marks the PR ready. Its work files (`context.json`, copies of the tickets and
specs, `body.md`) live in `.git/branch-to-pr/<source>/`, out of the working tree.

| Path | Role |
|---|---|
| [`skills/branch-to-pr/SKILL.md`](skills/branch-to-pr/SKILL.md) | The description model and where each part comes from |

`jidota pr` exit codes: 0 ok, 1 error, 2 nothing to propose.

Prerequisites: push rights on `origin`, and `gh` (GitHub) or `az` with the `azure-devops` extension
(Azure DevOps Repos), logged in with the right to create pull requests; `gh` read access to the
issues repository for GitHub tickets.

## Work items

The `/jidota:workitems` skill breaks a source document (audit report, code review, gap analysis,
spec) down into an Azure DevOps backlog, Epic > Feature > User Story > Task, every item in the same
fixed format and in English.

```
/jidota:workitems docs/MISSING_ERROR_LOGS.md
/jidota:workitems audit.md --org ABB-AU-PPO --project OeeService
```

| Step | Who |
|---|---|
| 1. Organization and project (arguments, else `origin`), process and its work item types, fields and allowed values, area and iteration paths, recent backlog items | `jidota workitems target` |
| 2. Read the document and every file it cites | the session |
| 3. Ask the user live what the document cannot say: which problem for whom, scope, paths, granularity, severity mapping | the session |
| 4. Write `plan.json`: hierarchy, titles, descriptions, acceptance criteria, points, priority, risk, Predecessor / Successor links | the session |
| 5. Check the plan against the rules and the process, every `file:line` and quoted line against the repository; write `proposal.md` | `jidota workitems check` |
| 6. **The user approves** the proposal | the session |
| 7. Create the items top-down with their parent link, then the Predecessor / Successor links, in batches, resuming after an error | `jidota workitems create` |

Every fact of an item comes from the document, from the code at the line cited, or from an answer
of the user (`answers.md`); what is still unknown goes to the open points, never into a guessed
sentence. No tags are ever set. `create` refuses a plan changed since its last clean `check`, and
every value goes to `az` through a file, so no HTML passes through a shell. Its work files
(`target.json`, `answers.md`, `plan.json`, `proposal.md`, `created.json`, `links.json`) live in
`.git/workitems/<document>/`, out of the working tree.

| Path | Role |
|---|---|
| [`skills/workitems/SKILL.md`](skills/workitems/SKILL.md) | The rules, the live questions and the field format of each level |

`jidota workitems` exit codes: 0 ok, 1 error, 3 the plan breaks a rule.

Prerequisites: `az` logged in with the `azure-devops` extension, and the right to create work items
in the project.

## Files

| Path | Role |
|---|---|
| [`.claude-plugin/plugin.json`](.claude-plugin/plugin.json) | Plugin manifest (`jidota`) |
| [`skills/spec-factory/SKILL.md`](skills/spec-factory/SKILL.md) | Spec factory orchestrator instructions |
| [`skills/branch-to-pr/SKILL.md`](skills/branch-to-pr/SKILL.md) | Branch to PR instructions |
| [`skills/workitems/SKILL.md`](skills/workitems/SKILL.md) | Work items instructions |
| [`agents/spec-writer.md`](agents/spec-writer.md) | What a spec is, how to write it |
| [`agents/ticket-writer.md`](agents/ticket-writer.md) | What a ticket is, how to cut a spec |
| [`agents/builder.md`](agents/builder.md), [`security-reviewer.md`](agents/security-reviewer.md), [`code-reviewer.md`](agents/code-reviewer.md), [`approver.md`](agents/approver.md) | The agents of the code factory, run by `jidota` |
