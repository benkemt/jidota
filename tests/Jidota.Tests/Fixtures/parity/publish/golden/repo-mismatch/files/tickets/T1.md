# T1 — CSV writer for orders

```yaml
id: T1
parent_spec:
depends_on: []
code_repo: https://github.com/benkemt/demo-app.git
base_commit: 1a2b3c4
start_branch: main
touches: [src/Orders/CsvWriter.cs]
```

### What are we building?
A writer that turns a list of orders into CSV text, UTF-8 with a BOM.

### Done when
- [new] An empty list gives the header row only (AC-1).
