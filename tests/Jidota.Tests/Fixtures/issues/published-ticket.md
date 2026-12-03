```yaml
id: T5
key: "#33"
parent_spec: https://github.com/contoso/specs/issues/30
depends_on: [T1, T3]
code_repo: https://dev.azure.com/contoso/shop/_git/shop
base_commit: 3f2e9f02
start_branch: dev
touches: installer/Steps/Web.ps1
```

### What are we building?
The frame of Factory/agents/ticket-writer.md, as published: parent_spec and key filled.

```yaml
id: T99
depends_on: [T7]
```
