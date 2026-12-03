# CLI error samples

Standard error of real `gh`, `az` and `git` runs, one file per row of `CliErrors.Table`
(`src/Jidota/Hosts/CliRetry.cs`), recorded on 2026-12-03 for ticket 07 with gh 2.83.0,
azure-cli 2.61.0 (extension azure-devops) and git for Windows.

| Sample | How it was recorded |
|---|---|
| `gh-s500`, `gh-s502`, `gh-s401`, `gh-s403`, `gh-s403rl`, `gh-s429`, `gh-s404` | `gh api http://127.0.0.1:<port>/s<code>/user` against a local server answering that status. The text before `(HTTP <code>)` is the `message` of the server's JSON body (written like GitHub's); `(HTTP <code>)` is gh's own. `s403rl` answers 403 with `X-RateLimit-Remaining: 0` and GitHub's rate limit message |
| `gh-graphql-notfound` | `gh pr list -R <missing owner>/<missing repo>` against github.com |
| `gh-refused` | `GH_HOST=localhost:9 gh api user` (nothing listens on port 9) |
| `gh-nohost` | `gh api https://jidota-nonexistent.invalid/user` |
| `gh-other` | `gh pr view --repo cli/cli not-a-number`: an ordinary failure |
| `az-404-real` | `az repos list` on a missing organisation of dev.azure.com, invalid PAT |
| `az-s401e`, `az-s403e`, `az-s404e`, `az-s429e` | `az repos pr list --organization http://127.0.0.1:<port>/s<code>e …` against the local server, empty response body |
| `az-s502` | same, status 502: az retries a 5xx itself (12 requests) before failing |
| `az-json-body` | same, status 401 with a JSON body holding a `message`: az prints the message without the code |
| `az-refused` | `--organization https://localhost:9` |
| `az-nohost` | `--organization https://jidota-nonexistent.invalid` |
| `git-s502`, `git-s401`, `git-s403`, `git-s404` | `git -c credential.helper= ls-remote http://127.0.0.1:<port>/s<code>/r.git`, `GIT_TERMINAL_PROMPT=0` |
| `git-refused` | `git ls-remote http://127.0.0.1:9/r.git` |
| `git-nohost` | `git ls-remote https://jidota-nonexistent.invalid/r.git` |
| `git-ssh-nohost` | `git ls-remote ssh://git@jidota-nonexistent.invalid/x.git` |
| `git-ssh-denied` | `git ls-remote git@github.com:…` with no usable SSH key (`BatchMode=yes`) |
| `git-other` | `git rev-parse --verify <missing revision>`: an ordinary failure |
