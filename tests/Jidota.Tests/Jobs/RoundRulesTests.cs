using Jidota.Data;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Tests.Data;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Tests.Jobs;

// Ticket 20: the review round rules, ported from round_cmd of factory.py. Table-driven.
[Trait("Category", "Unit")]
public sealed class RoundRulesTests : IDisposable
{
    private const int MaxRework = 2;
    private static readonly string[] Reviewers = ["security", "code"];

    private readonly string _jobFolder = Directory.CreateTempSubdirectory("jidota-round-rules-").FullName;

    public void Dispose() => Directory.Delete(_jobFolder, recursive: true);

    // A round's files, by name: "PASS", "CHANGES", "missing", or any other first line.
    private static RoundFiles Files(int round, params (string Name, string State)[] files) =>
        new(round, files.Any(f => f.Name == "human"), [.. files.Select(f => (f.Name, f.State switch
        {
            "PASS" => ReviewVerdict.Pass,
            "CHANGES" => ReviewVerdict.Changes,
            "missing" => ReviewVerdict.Missing,
            _ => ReviewVerdict.Malformed,
        }))]);

    private static ReviewRound Earlier(int number, params (string Reviewer, Verdict Verdict)[] verdicts) => new()
    {
        JobId = "001-t1-job",
        Number = number,
        Human = verdicts.Any(v => v.Reviewer == "human"),
        Verdicts = [.. verdicts.Select(v => new ReviewerVerdict { Reviewer = v.Reviewer, Verdict = v.Verdict })],
    };

    private static readonly ReviewRound[] TwoChangesRounds =
    [
        Earlier(1, ("security", Verdict.Pass), ("code", Verdict.Changes)),
        Earlier(2, ("security", Verdict.Changes), ("code", Verdict.Pass)),
    ];

    private static RoundOutcome Decide(RoundFiles files, IEnumerable<ReviewRound>? earlier = null, params string[] sentBack) =>
        RoundRules.Decide(files, MaxRework, earlier ?? [], sentBack.ToHashSet());

    // --- one test per row of the Next table ---------------------------------------------------------

    [Fact]
    public void Row_1_a_missing_file_waits_and_names_the_reviewer_to_send_back()
    {
        var outcome = Decide(Files(1, ("security", "PASS"), ("code", "missing")));

        Assert.Equal(RoundNext.Wait, outcome.Next);
        Assert.Equal(["code"], outcome.Missing);
        Assert.Equal(Verdict.Pending, outcome.Verdicts.Single(v => v.Reviewer == "code").Verdict);
        Assert.Null(outcome.Reason);
    }

    [Fact]
    public void Row_1_missing_comes_before_malformed()
    {
        var outcome = Decide(Files(1, ("security", "VERDICT: pass"), ("code", "missing")));

        Assert.Equal(RoundNext.Wait, outcome.Next);
        Assert.Equal(["code"], outcome.Missing);
        Assert.Equal(["security"], outcome.Invalid);
    }

    [Fact]
    public void Row_2_a_malformed_file_is_resent()
    {
        var outcome = Decide(Files(1, ("security", "VERDICT: pass"), ("code", "PASS")));

        Assert.Equal(RoundNext.Resend, outcome.Next);
        Assert.Equal(["security"], outcome.Invalid);
        Assert.Equal(Verdict.Invalid, outcome.Verdicts.Single(v => v.Reviewer == "security").Verdict);
    }

    [Fact]
    public void Row_3_round_1_with_both_PASS_approves()
    {
        var outcome = Decide(Files(1, ("security", "PASS"), ("code", "PASS")));

        Assert.Equal(RoundNext.Approve, outcome.Next);
        Assert.Equal(0, outcome.ReworkRoundsSpent);
    }

    [Fact]
    public void Row_4_round_1_with_one_CHANGES_reworks()
    {
        var outcome = Decide(Files(1, ("security", "PASS"), ("code", "CHANGES")));

        Assert.Equal(RoundNext.Rework, outcome.Next);
    }

    [Fact]
    public void Row_4_a_human_round_with_CHANGES_reworks_whatever_the_count()
    {
        // Two CHANGES rounds spent, then a human round: rework, not needs-human.
        var outcome = Decide(Files(3, ("human", "CHANGES")), TwoChangesRounds);

        Assert.True(outcome.Human);
        Assert.Equal(2, outcome.ReworkRoundsSpent);
        Assert.Equal(RoundNext.Rework, outcome.Next);
    }

    [Fact]
    public void Row_5_round_3_after_two_CHANGES_rounds_goes_to_needs_human()
    {
        var outcome = Decide(Files(3, ("security", "PASS"), ("code", "CHANGES")), TwoChangesRounds);

        Assert.Equal(2, outcome.ReworkRoundsSpent);
        Assert.Equal(RoundNext.NeedsHuman, outcome.Next);
        Assert.Equal("still CHANGES after 2 rework rounds", outcome.Reason);
    }

    // --- the human round -----------------------------------------------------------------------------

    [Fact]
    public void Round_3_after_a_human_round_2_reworks_the_count_is_reset()
    {
        ReviewRound[] earlier = [Earlier(1, ("security", Verdict.Changes), ("code", Verdict.Pass)), Earlier(2, ("human", Verdict.Changes))];

        var outcome = Decide(Files(3, ("security", "CHANGES"), ("code", "PASS")), earlier);

        Assert.Equal(0, outcome.ReworkRoundsSpent);
        Assert.Equal(RoundNext.Rework, outcome.Next);
    }

    [Fact]
    public void The_count_stops_at_the_last_human_round_and_counts_only_rounds_with_CHANGES()
    {
        ReviewRound[] earlier =
        [
            Earlier(1, ("security", Verdict.Changes), ("code", Verdict.Changes)),
            Earlier(2, ("human", Verdict.Changes)),
            Earlier(3, ("security", Verdict.Changes), ("code", Verdict.Pass)),
            Earlier(4, ("security", Verdict.Pass), ("code", Verdict.Pass)),
        ];

        // Given in any order: rounds 4 and 3 are walked back to the human round 2, and round 4 holds no CHANGES.
        var outcome = Decide(Files(5, ("security", "CHANGES"), ("code", "PASS")), earlier.Reverse());

        Assert.Equal(1, outcome.ReworkRoundsSpent);
        Assert.Equal(RoundNext.Rework, outcome.Next);
    }

    [Fact]
    public void A_human_round_expects_only_review_human_md()
    {
        var round = Directory.CreateDirectory(Path.Combine(_jobFolder, "round-2")).FullName;
        JobFiles.WriteHumanReview(_jobFolder, 2, "Keep the order of the headers.");
        // A reviewer file left in the folder does not count in a human round.
        File.WriteAllText(Path.Combine(round, "review-security.md"), "VERDICT: PASS\n");

        var files = RoundRules.Read(_jobFolder, 2, Reviewers);

        Assert.True(files.Human);
        Assert.Equal([("human", ReviewVerdict.Changes)], files.Files);
        Assert.Equal(RoundNext.Rework, RoundRules.Decide(files, MaxRework, TwoChangesRounds, new HashSet<string>()).Next);
    }

    [Fact]
    public void A_reviewer_round_expects_every_configured_reviewer_in_order()
    {
        Directory.CreateDirectory(Path.Combine(_jobFolder, "round-1"));
        File.WriteAllText(Path.Combine(_jobFolder, "round-1", "review-code.md"), "VERDICT: CHANGES\n\n1. fix\n");

        var files = RoundRules.Read(_jobFolder, 1, Reviewers);

        Assert.False(files.Human);
        Assert.Equal([("security", ReviewVerdict.Missing), ("code", ReviewVerdict.Changes)], files.Files);
    }

    // --- sent back once ------------------------------------------------------------------------------

    [Fact]
    public void A_reviewer_sent_back_for_a_malformed_file_that_fails_again_goes_to_needs_human()
    {
        var outcome = Decide(Files(1, ("security", "VERDICT: pass"), ("code", "PASS")), sentBack: "security");

        Assert.Equal(RoundNext.NeedsHuman, outcome.Next);
        Assert.Equal("security-reviewer: malformed round-1/review-security.md", outcome.Reason);
    }

    [Fact]
    public void A_reviewer_sent_back_for_a_missing_file_that_fails_again_goes_to_needs_human()
    {
        var outcome = Decide(Files(2, ("security", "PASS"), ("code", "missing")), sentBack: "code");

        Assert.Equal(RoundNext.NeedsHuman, outcome.Next);
        Assert.Equal("code-reviewer: missing round-2/review-code.md", outcome.Reason);
    }

    [Fact]
    public void A_reviewer_sent_back_that_now_writes_its_file_is_read_as_usual()
    {
        var outcome = Decide(Files(1, ("security", "PASS"), ("code", "PASS")), sentBack: "security");

        Assert.Equal(RoundNext.Approve, outcome.Next);
    }

    [Fact]
    public void A_reviewer_sent_back_once_does_not_stop_another_reviewer_failing_for_the_first_time()
    {
        // security was resent and is fine now; code fails for the first time: it is sent back too.
        var outcome = Decide(Files(1, ("security", "PASS"), ("code", "nonsense")), sentBack: "security");

        Assert.Equal(RoundNext.Resend, outcome.Next);
        Assert.Equal(["code"], outcome.Invalid);
    }

    [Theory]
    [InlineData("builder", "build.md", nameof(FileProblem.Malformed), "builder: malformed build.md")]
    [InlineData("builder", "build.md", nameof(FileProblem.Missing), "builder: missing build.md")]
    [InlineData("approver", "decision.md", nameof(FileProblem.Malformed), "approver: malformed decision.md")]
    [InlineData("approver", "decision.md", nameof(FileProblem.Missing), "approver: missing decision.md")]
    public void Build_md_and_decision_md_follow_the_same_rule(string agent, string file, string problem, string reason)
    {
        var first = RoundRules.SendBackOnce(agent, file, Enum.Parse<FileProblem>(problem), alreadySentBack: false);
        var second = RoundRules.SendBackOnce(agent, file, Enum.Parse<FileProblem>(problem), alreadySentBack: true);

        Assert.False(first.ToNeedsHuman);
        Assert.Null(first.NeedsHumanReason);
        Assert.True(second.ToNeedsHuman);
        Assert.Equal(reason, second.NeedsHumanReason);
    }

    [Fact]
    public void The_problem_of_build_md_and_decision_md_comes_from_their_first_line()
    {
        Assert.Equal(FileProblem.Missing, RoundRules.ProblemOf(BuildStatus.Missing));
        Assert.Equal(FileProblem.Malformed, RoundRules.ProblemOf(BuildStatus.Malformed));
        Assert.Null(RoundRules.ProblemOf(BuildStatus.Done));
        Assert.Null(RoundRules.ProblemOf(BuildStatus.Blocked));
        Assert.Equal(FileProblem.Missing, RoundRules.ProblemOf(ApproverDecision.Missing));
        Assert.Equal(FileProblem.Malformed, RoundRules.ProblemOf(ApproverDecision.Malformed));
        Assert.Null(RoundRules.ProblemOf(ApproverDecision.Approve));
        Assert.Null(RoundRules.ProblemOf(ApproverDecision.Escalate));
    }
}

// Ticket 20, step 6: each round's verdicts in review_rounds, on a real PostgreSQL.
[Trait("Category", "Integration")]
public sealed class RoundRulesStoreTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string JobId = "001-t1-first-job";

    [Fact]
    public async Task A_round_is_stored_once_per_job_and_number_and_replaced_by_a_later_decision()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        await database.InTransactionAsync((db, _) =>
        {
            db.Jobs.Add(new Job
            {
                Id = JobId, TicketUrl = "https://github.com/owner/specs/issues/41", TicketId = "T1", Title = "First job",
                SpecUrl = "https://github.com/owner/specs/issues/40", SpecTitle = "The spec", CodeRepository = "https://github.com/owner/repo",
                StartBranch = "main", Branch = "factory/" + JobId, Worktree = "/data/jidota/worktrees/" + JobId,
                CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
            });
            return Task.CompletedTask;
        });

        var first = RoundRules.Decide(new RoundFiles(1, false, [("security", ReviewVerdict.Malformed), ("code", ReviewVerdict.Pass)]), 2, [], new HashSet<string>());
        await database.InTransactionAsync((db, ct) => RoundRules.StoreAsync(db, JobId, first, ct));
        var resent = RoundRules.Decide(new RoundFiles(1, false, [("security", ReviewVerdict.Changes), ("code", ReviewVerdict.Pass)]), 2, [], new HashSet<string> { "security" });
        await database.InTransactionAsync((db, ct) => RoundRules.StoreAsync(db, JobId, resent, ct));
        var human = RoundRules.Decide(new RoundFiles(2, true, [("human", ReviewVerdict.Changes)]), 2, [], new HashSet<string>());
        await database.InTransactionAsync((db, ct) => RoundRules.StoreAsync(db, JobId, human, ct));

        await using var read = database.CreateContext();
        var rounds = await read.ReviewRounds.Where(r => r.JobId == JobId).OrderBy(r => r.Number).ToListAsync();
        Assert.Equal(2, rounds.Count);
        Assert.False(rounds[0].Human);
        Assert.Equal([("security", Verdict.Changes), ("code", Verdict.Pass)], rounds[0].Verdicts.Select(v => (v.Reviewer, v.Verdict)));
        Assert.True(rounds[1].Human);
        Assert.Equal([("human", Verdict.Changes)], rounds[1].Verdicts.Select(v => (v.Reviewer, v.Verdict)));
        // Stored with the words of the review files.
        var stored = await read.Database.SqlQuery<string>($"SELECT verdicts::text AS \"Value\" FROM review_rounds WHERE number = 1").SingleAsync();
        Assert.Contains("CHANGES", stored);
        Assert.Contains("PASS", stored);
        // The stored rounds feed the next decision: round 3 after the human round 2 starts a new count.
        Assert.Equal(0, RoundRules.Decide(new RoundFiles(3, false, [("security", ReviewVerdict.Changes), ("code", ReviewVerdict.Pass)]), 2, rounds, new HashSet<string>()).ReworkRoundsSpent);
    }
}
