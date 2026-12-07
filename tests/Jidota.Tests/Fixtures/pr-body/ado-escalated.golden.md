> **Escalated: a human decides.** A public contract changed: the response headers of every endpoint (build.md, Round 1), see `#12` of the spec.

- Ticket: T5 — https://github.com/owner/specs/issues/41
- Spec: Spec 30 — Remove the server headers — https://github.com/owner/specs/issues/40
- Job: `007-t5-remove-server-header`, `factory/007-t5-remove-server-header` → `main`

## Proof

| Done when | Test | Command | Result |
|---|---|---|---|
| [new] AC-1 No Server header | `ServerHeaderTests.NoHeader` | `dotnet test --filter ServerHeader` | pass — `Passed: 3` |

## Test counts

| | Passed | Failed | Skipped |
|---|---|---|---|
| Before | 120 | 0 | 2 |
| After | 123 | 0 | 2 |

## Reviews

| Round | security | code |
|---|---|---|
| 1 | PASS | PASS |

## Decision: ESCALATE

- A public contract changed: the response headers of every endpoint (build.md, Round 1), see `#12` of the spec.
- Diff: 3 files, +40 / -2, all in touches

Draft opened by the JidoTa code factory. Job files: `jobs/007-t5-remove-server-header/` in the jidota folder (not in the repository). Marking it ready, approving and completing it stay human.
