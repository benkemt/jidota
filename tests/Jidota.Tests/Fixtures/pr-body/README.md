# PR description fixtures (ticket 24)

`build.md` (a build and one rework round), `build-no-round.md` (the build only), `decision.md` (ESCALATE) and
`decision-approve.md` are job files in the formats of `Factory/agents/builder.md` and `approver.md`.

The `*.golden.md` files are the descriptions `PullRequestDescription.Build` gives for them. Their common parts
were checked against `pr_body` of `factory.py` for the same job; they differ from it only where ticket 24 does:

- the footer names the job folder in the jidota folder, not `factory/jobs/` of the code repository;
- on a GitHub host, a `## Features` section names the `(scope)` work items;
- every bare `#<n>` outside code is put in a code span (`#41`), so the host links no wrong issue or work item.
