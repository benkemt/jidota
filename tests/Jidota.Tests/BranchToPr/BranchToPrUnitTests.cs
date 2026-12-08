using Jidota.BranchToPr;
using Jidota.Data;

namespace Jidota.Tests.BranchToPr;

// Ticket 39: the readings of a commit subject (factory_subjects of the script), the job of the database as collect shows
// it, and the sources skipped when config.json is missing.
[Trait("Category", "Unit")]
public sealed class BranchToPrUnitTests
{
    [Theory]
    [InlineData("T1 - CSV writer (demo)", new[] { "T1 - CSV writer (demo)" })]
    [InlineData("T2 - Export endpoint (#103) - round 2", new[] { "T2 - Export endpoint (#103)" })]
    [InlineData("Merged PR 41: T2 - Export endpoint (#103)", new[] { "T2 - Export endpoint (#103)" })]
    [InlineData("T1 - Title (#36) (#12)", new[] { "T1 - Title (#36)", "T1 - Title (#36) (#12)" })]
    [InlineData("Fix typo in the orders page", new string[0])]
    public void A_commit_subject_gives_its_ticket_subjects(string subject, string[] expected) =>
        Assert.Equal(expected, Jidota.BranchToPr.BranchToPr.FactorySubjects(subject));

    [Fact]
    public void A_job_of_the_database_gives_its_subject_stage_rounds_and_last_pr()
    {
        var job = new Job
        {
            Id = "004-t2-export", TicketUrl = "https://github.com/benkemt/demo-specs/issues/103", TicketId = "T2", Key = "#103",
            Title = "Export endpoint", SpecUrl = "https://github.com/benkemt/demo-specs/issues/101", SpecTitle = "Export",
            CodeRepository = "https://dev.azure.com/demo-org/Demo/_git/demo-app", StartBranch = "main", Branch = "factory/004-t2-export",
            Worktree = "w", Stage = JobStage.NeedsHuman,
        };
        ReviewRound Round(int number, Verdict verdict) => new()
        {
            JobId = job.Id, Number = number, Verdicts = [new ReviewerVerdict { Reviewer = "code", Verdict = verdict }],
        };

        var branchJob = DatabaseJobSource.ToBranchJob(job, [Round(2, Verdict.Pass), Round(1, Verdict.Changes)],
            [new PullRequestRecord { Id = 1, JobId = job.Id, Host = PullRequestHost.AzureDevOps, Number = 30, Url = "u30" },
             new PullRequestRecord { Id = 2, JobId = job.Id, Host = PullRequestHost.AzureDevOps, Number = 31, Url = "u31" }]);

        Assert.Equal("T2 - Export endpoint (#103)", branchJob.Subject);
        Assert.Equal("needs-human", branchJob.Stage);
        Assert.Equal("""[{"code":"CHANGES"},{"code":"PASS"}]""", branchJob.Rounds.ToJsonString());
        Assert.Equal("""{"url":"u31","number":31,"host":"ado"}""", branchJob.PullRequest!.ToJsonString());
    }

    [Fact]
    public void Without_config_json_neither_the_jobs_nor_the_issues_repository_are_looked_in()
    {
        var data = Directory.CreateTempSubdirectory("jidota-pr-sources-").FullName;
        try
        {
            var sources = TicketSourcesFromConfig.Load(new JidotaPaths(data));

            Assert.Null(sources.IssuesRepository);
            Assert.Equal(TicketSourcesFromConfig.NoConfig, sources.IssuesMissing);
            var lookup = sources.Jobs.ReadAsync(CancellationToken.None).GetAwaiter().GetResult();
            Assert.Empty(lookup.Jobs);
            Assert.Equal(TicketSourcesFromConfig.NoConfig, lookup.Missing);
        }
        finally
        {
            Directory.Delete(data, recursive: true);
        }
    }

    [Theory]
    [InlineData("### Done when\n- a\n- b\n\n### How to check\n- c\n", "Done when", "- a\n- b")]
    [InlineData("### Done when\n- a\n", "Done when", "- a")]
    [InlineData("### Done when\n- a\n", "Out of scope", null)]
    public void Heading_gives_the_body_of_a_section(string text, string name, string? expected) =>
        Assert.Equal(expected, Jidota.BranchToPr.BranchToPr.Heading(text, name));
}
