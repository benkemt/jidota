# Export orders as CSV

```yaml
sources:
  - ADO #1084 (scope): Export orders
  - ADO #1086 (scope): Download button
  - docs/export.md (context): Export rules; the column list
child_specs: [https://github.com/benkemt/demo-specs/issues/102, https://github.com/benkemt/demo-specs/issues/103, https://github.com/benkemt/demo-specs/issues/104]
code_repo: https://github.com/benkemt/demo-app.git
base_commit: 1a2b3c4
```

## Outcome and scope
- Operators download the orders of one day as a CSV file, from the orders page.
- Non-goals: other formats; scheduled exports.

## Required behavior

| Situation | Expected result |
|---|---|
| Day with orders | A CSV file, one row per order, with the columns of `docs/export.md` |
| Day without order | A CSV file with the header only |

## Acceptance criteria
- AC-1 The file opens in Excel with accents intact (é, ü, —).
