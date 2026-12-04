# az output samples

Standard output of real `az repos pr` runs (azure-cli 2.61.0, extension azure-devops 1.0.4), read by
`AzureDevOpsHostTests` through a fake process runner, so the tests never start `az`. Recorded on
2026-12-04 for ticket 10.

No Azure DevOps project is readable by `az` without an account, and the owner's organisation holds
client work: `az` ran against `fake_ado_server.py`, a local server that answers the Azure DevOps REST
routes `az` calls (resource locations, `git/pullRequests`, `git/repositories/{repo}/pullRequests`,
`wit/workItems`) with `GitPullRequest` objects written after the REST reference: organisation
`demo-org`, project `Demo Project` (with a space), repository `demo-app`. The JSON is what `az` printed
from those answers: its own model, key names and order, `null` fields included.

| Sample | Command (each with `--organization http://127.0.0.1:<port>/demo-org -o json`, `AZURE_DEVOPS_EXT_PAT` set, `AZURE_DEVOPS_CACHE_DIR` empty) |
|---|---|
| `pr-show-active`, `pr-show-completed`, `pr-show-abandoned` | `az repos pr show --id 41` / `42` / `43`; the server answers status `active` (draft), `completed`, `abandoned`. An active PR has a `lastMergeCommit` too: the merge Azure DevOps prepares, not a merge into the target |
| `pr-list`, `pr-list-empty` | `az repos pr list --project "Demo Project" --repository demo-app --source-branch factory/001-t1-first-job --status active`, then with a branch that has no PR |
| `pr-create` | `az repos pr create --draft true --project "Demo Project" --repository demo-app --source-branch factory/001-t1-first-job --target-branch main --title "T1 - First job (#41)" --description @<file>` |

What `az` sent to the server, from its request log:

- `pr create`: `POST {org}/Demo%20Project/_apis/git/repositories/demo-app/pullRequests` with
  `isDraft: true` and the file's text as `description`.
- `pr update --title … --description @<file>` and `pr update --status abandoned`: one `PATCH` of the
  pull request, with only those fields.
- `pr work-item add --id 41 --work-items 1084 1085`: per work item, one `PATCH
  {org}/_apis/wit/workItems/<id>` whose only operation adds a relation to `/relations/-`: `rel:
  ArtifactLink`, `url: vstfs:///Git/PullRequestId/<project id>%2F<repo id>%2F41`, `name: Pull
  Request`. No field of the work item is written: the link is all (§1 non-goal).
