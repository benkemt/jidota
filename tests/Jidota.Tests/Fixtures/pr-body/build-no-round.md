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
