# gh output samples

Standard output (and one standard error) of real `gh` runs, read by `GitHubHostTests` through a fake
process runner, so the tests never start `gh`. Recorded on 2026-12-04 for ticket 09 with gh 2.83.0.

| Sample | How it was recorded |
|---|---|
| `pr-view-open`, `pr-view-merged`, `pr-view-closed` | `gh pr view <n> -R cli/cli --json state,mergeCommit` on PRs 15192, 15223 and 15221 of the public `cli/cli` |
| `pr-list`, `pr-list-empty` | `gh pr list -R cli/cli --head <branch> --state open --json number,url`, with the head branch of PR 15192, then with a branch that does not exist |
| `issue-view` | `gh issue view 15187 -R cli/cli --json number,title,body,state,url` |
| `field-list` | `gh project field-list 2 --owner benkemt --format json` on the owner's test Project, unchanged |
| `project-view` | `gh project view 2 --owner benkemt --format json`, unchanged |
| `item-list` | `gh project item-list 2 --owner benkemt --limit 100 --format json`, **edited**: the first 4 items kept, their titles and bodies replaced by demo text, the repository renamed `spec-demo`, the Status values set to Ready, In Progress, Todo and Done (all were Done), `totalCount` set to 4. Keys, ids and structure are as recorded |
| `item-list-truncated` | the same recording with 2 items kept and the real `totalCount` (14): what a `--limit` below the size of the Project gives |
| `sub-issues` | `gh api "repos/benkemt/spec-elubcel/issues/1/sub_issues?per_page=100"`, **edited**: the first 3 sub-issues kept, titles and bodies replaced, the repository renamed `spec-demo`, the third one set to `open` (`closed_at`, `state_reason` null) |
| `scope-error.txt` | standard error of `gh project item-list 1 --owner @me --format json` with `GH_HOST=github.localhost` against a local server answering the GraphQL error `INSUFFICIENT_SCOPES` (header `X-Accepted-OAuth-Scopes: read:project`), as GitHub does for a token without the `project` scope; the message is gh's own |

The edits remove the text of the owner's real tickets; they do not change the shape `gh` gives.

Added on 2026-12-04 for ticket 13 (`jidota init`), gh 2.83.0:

| Sample | How it was recorded |
|---|---|
| `field-options` | `gh api graphql -f query=<GitHubHost.OptionsQuery> -f fieldId=<Status field>` on the owner's test Project (Todo, Ready, In Progress, Done), unchanged |
| `field-options-six`, `update-field-options` | on a temporary Project created for the check (`gh project create`, deleted afterwards), after `jidota init` added In Review and Needs human: the same query, then `gh api graphql --input <file>` with `GitHubHost.UpdateOptionsMutation` sending the six options as they were (a change of nothing), unchanged |
| `auth-status` | `gh auth status --active --hostname github.com --json hosts`, unchanged: gh prints no token without `--show-token` |
