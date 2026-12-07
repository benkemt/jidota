# Remove the server headers from the IIS sites

```yaml
sources:
  - ADO #1084 (scope): Remove the Server header
  - ADO #1086 (scope): Remove the X-Powered-By header
  - https://github.com/contoso/specs/issues/12 (scope): Headers on the API: also the dev site
  - ADO #1001 (context): Security audit 2026; listed the headers to remove
  - docs/install.md (context): Installation guide
child_specs:
  - https://github.com/contoso/specs/issues/31
  - https://github.com/contoso/specs/issues/32
code_repo: https://dev.azure.com/contoso/shop/_git/shop
base_commit: 3f2e9f02
```

## Outcome and scope
- The frame of Factory/agents/spec-writer.md, as published.

A line with a | pipe and ```` four backticks.
