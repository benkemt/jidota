STATUS: DONE

# Build — 007-t5-remove-server-header

## Proof
| Done when | Test | Command | Result |
|---|---|---|---|
| [new] AC-1 No Server header | `ServerHeaderTests.NoHeader` | `dotnet test --filter ServerHeader` | pass — `Passed: 3` |

## Test counts
| | Passed | Failed | Skipped |
|---|---|---|---|
| Before | 120 | 0 | 2 |
| After | 123 | 0 | 2 |

## Round 1

| Finding | Answer |
|---|---|
| security 1 — src/Web/Startup.cs:40 | fixed in src/Web/Startup.cs:42, commit "T5 - Remove the Server header (#41) - round 1" |

| Done when | Test | Command | Result |
|---|---|---|---|
| [new] AC-1 No Server header | `ServerHeaderTests.NoHeader` | `dotnet test --filter ServerHeader` | pass — `Passed: 4` |

| | Passed | Failed | Skipped |
|---|---|---|---|
| Before | 123 | 0 | 2 |
| After | 124 | 0 | 2 |
