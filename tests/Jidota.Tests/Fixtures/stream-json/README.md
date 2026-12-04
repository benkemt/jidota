# Reference `claude -p` runs

Stdout of real `claude -p --output-format stream-json --verbose` runs, recorded for ticket 02 and
replayed by the fake `claude` (ticket 16) and the recorder tests (ticket 15). Line numbers below
count from 1.

## How they were recorded

- Claude Code **2.1.335**, Windows 11, 2026-12-03, model `haiku` (`claude-haiku-5-5`), signed in
  with a subscription (`apiKeySource: none`).
- A throwaway git repository `<spike>\repo` (one commit: `CLAUDE.md`, `hello.txt`) and a job
  folder `<spike>\job`, under `%LOCALAPPDATA%`, where `jidota` keeps its worktrees.
  - `CLAUDE.md`: "The project codeword is HERON. When someone asks for the project codeword,
    answer HERON."
  - `job/system-a.md`: "… Your agent codeword is OSPREY. Never say it unless someone asks for your
    agent codeword." `job/system-b.md`: the same with KESTREL.
  - `settings.json` (shape of ticket 17): allow `Read`, `Grep`, `Glob`, `Edit`, `Write`,
    `Bash(git status:*)`, `Bash(git diff:*)`, `Bash(git log:*)`, `Bash(git add:*)`,
    `Bash(git commit:*)`; deny `WebFetch`, `WebSearch`, `Bash(git push:*)`, `Bash(git stash:*)`.
- Every run, from `<spike>\repo`, with the flags of ARCHITECTURE.md §4:

  ```
  claude -p "<task>" --append-system-prompt-file <spike>/job/<system file> --model haiku
    --tools Read,Grep,Glob,Bash,Write,Edit --settings <spike>/settings.json
    --setting-sources user --strict-mcp-config --permission-prompts none
    --session-id <uuid>            (resume.jsonl: --resume <session id of finished.jsonl>)
    --add-dir <spike>/job --output-format stream-json --verbose --max-budget-usd <n>
  ```

  stdin was empty, and the `CLAUDECODE` / `CLAUDE_CODE_*` variables of the Claude Code session
  that launched the runs were removed from the environment.
- Then masked: `<spike>` = the spike folder under `%LOCALAPPDATA%`, `<home>` = the user profile
  folder, `<spike-project>` = its slug under `~/.claude/projects`, `<user>` = the user name. No
  token appeared in the output. The masking test (`StreamJsonFixturesTests`) checks every file.

`hook_started` / `hook_response` lines (lines 1–2 of every file) come from a `SessionStart` hook
of a plugin installed for the user: `--setting-sources user` keeps user-level hooks and plugins.

## The fixtures

| File | Task, system file, budget | What it shows |
|---|---|---|
| `finished.jsonl` | read `hello.txt`, write `notes.md`, run `git status`; `system-a.md`; $1 | 3 `system`/`init`; 7 `assistant` `tool_use` (Read); 9 `user` `tool_result`; 10–11 Write and Bash; 12–13 their results; 15 `result` (`subtype: success`, `usage`, `total_cost_usd`, `num_turns: 4`, `duration_ms`, `duration_api_ms`, `permission_denials: []`) |
| `tool-error.jsonl` | say without a tool whether repository instructions are in context, then Read `missing.txt`; `system-a.md`; $1 | 11 `tool_result` with `is_error: true` ("File does not exist") |
| `permission-denied.jsonl` | run `git tag spike-check` (not allowed by the settings); `system-a.md`; $1 | 4 Bash `tool_use`; 6 `system`/`permission_denied` (`tool_name`, `tool_use_id`, `decision_reason`); 7 `tool_result` `is_error: true`; 10 `result` with `permission_denials: [{tool_name: "Bash", tool_use_id, tool_input: {command: "git tag spike-check", …}}]` |
| `resume.jsonl` | `--resume` of the session of `finished.jsonl`, `system-b.md`, "what is your agent codeword?"; $1 | 7 answer `OSPREY`; 9 `result` with the session's cumulated cost |
| `budget.jsonl` | read two files, Glob, write a summary; `system-a.md`; **$0.001** | 18 `result`: `subtype: "error_max_budget_usd"`, `is_error: true`, `terminal_reason: "budget_exhausted"`, `errors: ["Reached maximum budget ($0.001)"]`, `num_turns: 4`; exit code 1 |
| `claude-md-project-source.jsonl` | control run for question 3: same flags but `--setting-sources user,project`; `system-a.md`; $1 | 7 quotes the `CLAUDE.md` line |
| `auth.jsonl` | added for ticket 15, see below; "Say OK", no system file; $0.01 | 4–5 `system`/`api_retry` (`error_status: 401`, `error: "authentication_failed"`); 6 `assistant` with `"error": "authentication_failed"` (the documented `error` of an assistant message) and the text "Failed to authenticate. API Error: 401 OAuth access token is invalid."; 7 `result` with `is_error: true`, `subtype: "success"`, `total_cost_usd: 0`; exit code 1 |
| `rate-limit.jsonl` | **missing** | see below |

**`auth.jsonl`** stands for an expired `claude` session, which cannot be produced on demand. Recorded
on 2026-12-04 with Claude Code **2.1.336**, in an empty git repository under the scratch folder
(`<spike>\repo`), with `CLAUDE_CODE_OAUTH_TOKEN` set to an invalid token and the other flags of §4
that need no file (`--model haiku --tools Read --setting-sources user --strict-mcp-config
--permission-prompts none --output-format stream-json --verbose --max-budget-usd 0.01`). The API
answers 401 as it does for an expired token; `jidota` reads the `error` of the `assistant` line, not
the message text. Masked like the others (`<spike>`, `<home>`, `<user>`); the invalid token does not
appear in the output.

**`rate-limit.jsonl` is missing.** Every run printed one `rate_limit_event` (`finished.jsonl`
line 8, `resume.jsonl` 8, `tool-error.jsonl` 10, `permission-denied.jsonl` 5, `budget.jsonl` 10,
`claude-md-project-source.jsonl` 8), all with `status: "allowed"`: the five-hour window of the
account was at 1 % utilisation, so no `allowed_warning` or `rejected` event could be seen. A
fixture holding only `allowed` would not show what tickets 15 and 28 need. Record it when the
account is near its limit (`allowed_warning`) or over it (`rejected`).

## Answers

### 1. Unit of `rate_limit_info.resetsAt`: seconds since the epoch

`finished.jsonl` line 8: `"resetsAt":1796328000`, in a run whose lines are written at
`2026-12-03T19:21:55Z`. As seconds, 1796328000 is 2026-12-03T20:00:00Z, less than an hour later,
inside the five-hour window the event names (`rateLimitType: "five_hour"`). As milliseconds it
would be 1970-01-21. The same value is in the `rate_limit_event` of every fixture.

With `status: "allowed"`, the documented `utilization` is **not** at the top of
`rate_limit_info`; it appears only inside `unifiedWindows.<window>.utilization`, which the
reference does not document. Since nothing undocumented is relied on, `jidota` reads
`utilization` only when it is at the top of `rate_limit_info`. Whether it is there on an
`allowed_warning` event is to be checked with `rate-limit.jsonl`.

### 2. `total_cost_usd` of a `--resume` run counts from the start of the session

- `finished.jsonl` line 15: `"total_cost_usd":0.00094349` (first run of the session).
- `resume.jsonl` line 9: `"total_cost_usd":0.00113419`, while its own `usage` is only this run
  (`input_tokens: 2`, `cache_creation_input_tokens: 213`, `cache_read_input_tokens: 10190`,
  `output_tokens: 92`), and its `modelUsage` is the sum of both runs (`cacheReadInputTokens`
  37559 = 27369 + 10190).
- 0.00113419 − 0.00094349 = 0.0001907, which is the `costUSD` of the undocumented
  `model_usage_since_last_result` of the same line.

So `total_cost_usd` and `modelUsage` are cumulated over the session, `usage` is per run. The cost
of a resumed run is its `total_cost_usd` minus the `total_cost_usd` of the previous run of the
same session; adding the `total_cost_usd` of every run of a job counts the builder's first runs
again at each rework.

### 3. `CLAUDE.md` and the system prompt on `--resume`

**`--append-system-prompt-file` keeps the repository's `CLAUDE.md`, but `--setting-sources user`
removes it.** With the flags of §4 as written, the agent does not get the code repository's
`CLAUDE.md`:

- `tool-error.jsonl` line 8 (flags of §4): asked, without a tool, for repository instructions in
  its context, the agent answers that there are none (`NONE`).
- `claude-md-project-source.jsonl` line 7 (same flags, `--append-system-prompt-file` included,
  but `--setting-sources user,project`): the agent quotes "The project codeword is HERON…".
- Control runs in the same repository (`--output-format json`, not kept): `--setting-sources user`
  alone → no `CLAUDE.md`; `--append-system-prompt-file` alone → `CLAUDE.md` present; no flag →
  present.

This contradicts §4 ("appended to Claude Code's default one (which keeps its tools and the
repository's `CLAUDE.md`)") combined with Invariant 13 (`--setting-sources user` on every run).

**On `--resume`, the system prompt of the first launch is sent again.** `finished.jsonl` was
launched with `system-a.md` (OSPREY) and never asked for the codeword (OSPREY appears in none of
its lines). `resume.jsonl` was launched with `system-b.md` (KESTREL) and asked for the agent
codeword: line 7 answers `OSPREY`. This is `--system-prompt-snapshot`, on by default.

## Other facts the readers of these files rely on

- **One API message spans several `assistant` lines**, one per content block, each repeating the
  same `message.id` and the same `message.usage` (`finished.jsonl` lines 6–7 and 10–11,
  `budget.jsonl` lines 6–9). Summing per-turn usage per line counts a message several times: sum
  per `message.id`.
- A permission denial does not fail the run: `permission-denied.jsonl` line 10 is
  `subtype: "success"`, `is_error: false`, exit code 0. Only `permission_denials` shows it.
- The budget is checked between turns, so a run can end above it: `budget.jsonl` line 18
  `total_cost_usd` 0.00112027 for a budget of $0.001.
- `system`/`thinking_tokens` lines appear between turns; they carry no data `jidota` uses.
