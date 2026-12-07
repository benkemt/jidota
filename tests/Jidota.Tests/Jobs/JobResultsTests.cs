using Jidota.Data;
using Jidota.Jobs;
using Jidota.Spec;

namespace Jidota.Tests.Jobs;

// Ticket 25: the parts of the job result read from the job files and the spec.
[Trait("Category", "Unit")]
public sealed class JobResultsTests
{
    // build.md as builder.md writes it: the build's Test counts, then two rework rounds appended, each with its Proof
    // and Test counts again.
    private const string BuildWithTwoRounds = """
        STATUS: DONE

        # Build — 005-t5-remove-server-header-iis

        ## Proof
        | Done when | Test | Command | Result |
        |---|---|---|---|
        | [new] AC-2 header gone | HeaderTests | `dotnet test` | pass |

        ## Test counts
        | | Passed | Failed | Skipped |
        |---|---|---|---|
        | Before | 120 | 2 | 3 |
        | After | 125 | 0 | 3 |

        ## Files outside touches
        - src/Program.cs — the middleware is registered there

        ## Round 1

        | Finding | Answer |
        |---|---|
        | security 1 — src/Api.cs:12 | fixed in src/Api.cs:14 |

        ## Proof
        | Done when | Test | Command | Result |
        |---|---|---|---|
        | [new] AC-2 header gone | HeaderTests | `dotnet test` | pass |

        ## Test counts
        | | Passed | Failed | Skipped |
        |---|---|---|---|
        | Before | 125 | 0 | 3 |
        | After | 126 | 0 | 3 |

        ## Round 2

        | Finding | Answer |
        |---|---|
        | code 1 — src/Api.cs:20 | not fixed: out of scope |

        ### Test counts
        | | Passed | Failed | Skipped |
        |---|---|---|---|
        | Before | 126 | 0 | 3 |
        | After | 126 | 1 | 2 |
        """;

    [Fact]
    public void Test_counts_are_read_from_the_build_section_and_each_round()
    {
        var counts = JobResults.ParseTestCounts(BuildWithTwoRounds);

        Assert.Equal(
        [
            (0, 120, 2, 3, 125, 0, 3),
            (1, 125, 0, 3, 126, 0, 3),
            (2, 126, 0, 3, 126, 1, 2),
        ], counts.Select(c => (c.Round, c.BeforePassed, c.BeforeFailed, c.BeforeSkipped, c.AfterPassed, c.AfterFailed, c.AfterSkipped)));
    }

    [Fact]
    public void A_build_md_with_no_Test_counts_table_gives_no_counts_and_no_error()
    {
        Assert.Empty(JobResults.ParseTestCounts("STATUS: BLOCKED\n\n# Build — 001-t1-x\n\n- Pass: 2 — Plan\n- Reason: no port\n"));
        Assert.Empty(JobResults.ParseTestCounts(""));
        // A heading with no table under it is no table either.
        Assert.Empty(JobResults.ParseTestCounts("STATUS: DONE\n\n## Test counts\n\nnot run\n"));
    }

    [Fact]
    public void A_cell_left_empty_or_not_a_number_is_absent_and_columns_are_found_by_their_header()
    {
        // The template left as is, CRLF line endings, a byte order mark, and columns in another order.
        var counts = Assert.Single(JobResults.ParseTestCounts(
            "﻿STATUS: DONE\r\n\r\n## Test counts\r\n| | Skipped | Passed |\r\n|---|---|---|\r\n| Before | | |\r\n| After | 4 | n/a |\r\n"));

        Assert.Equal((0, (int?)null, (int?)null, (int?)null, (int?)null, (int?)null, (int?)4),
            (counts.Round, counts.BeforePassed, counts.BeforeFailed, counts.BeforeSkipped, counts.AfterPassed, counts.AfterFailed, counts.AfterSkipped));
    }

    [Fact]
    public void Only_scope_lines_naming_an_ADO_work_item_or_a_GitHub_issue_are_work_items_once_each()
    {
        const string spec = """
            ```yaml
            child_specs:
              - T1
            sources:
              - ADO #1084 (scope): Hide the server version
              - ADO #1084 (scope): Hide the server version
              - https://github.com/owner/specs/issues/7 (scope): The feature issue
              - ADO #1090 (context): Security audit 2026
              - docs/audit.md (scope): a document
            ```
            """;

        var items = JobResults.WorkItems("001-t1-x", "The spec", spec);

        Assert.Equal(
        [
            ("001-t1-x", Tracker.AzureDevOps, "1084", (string?)"Hide the server version"),
            ("001-t1-x", Tracker.GitHub, "https://github.com/owner/specs/issues/7", "The feature issue"),
        ], items.Select(w => (w.JobId, w.Tracker, w.ItemId, w.Title)));
        Assert.Empty(JobResults.WorkItems("001-t1-x", "The spec", "The spec body, no yaml.\n"));
    }

    [Fact]
    public void The_outcome_is_set_by_the_final_transitions_only()
    {
        Assert.Equal(
            [JobOutcome.Done, JobOutcome.NeedsHuman, JobOutcome.Blocked, JobOutcome.Cancelled],
            new[] { JobStage.Done, JobStage.NeedsHuman, JobStage.Blocked, JobStage.Cancelled }.Select(s => JidotaDatabase.OutcomeOf(s)!.Value));
        Assert.All(new[] { JobStage.Created, JobStage.Build, JobStage.Review, JobStage.Rework, JobStage.Approve, JobStage.Pr },
            s => Assert.Null(JidotaDatabase.OutcomeOf(s)));
    }

    [Fact]
    public void The_first_reason_of_decision_md_is_its_first_dash_line_for_APPROVE_as_for_ESCALATE()
    {
        Assert.Equal("Every Done when line has its proof (build.md, Proof).",
            JobFiles.FirstReason("APPROVE\n\n# Decision — 001-t1-x\n\n- Every Done when line has its proof (build.md, Proof).\n- Diff: 2 files, +10 / -1, all in touches\n"));
        Assert.Null(JobFiles.FirstReason("APPROVE\n\n# Decision\n"));
    }
}
