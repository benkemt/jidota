using System.Diagnostics;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Spec;
using Jidota.Tests.Data;
using Jidota.Tests.Hosts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Jobs;

/// <summary>Project items for the scheduler tests: a spec and its tickets, in memory.</summary>
internal static class SchedulerBoard
{
    public const string SpecUrl = "https://github.com/owner/specs/issues/40";
    public const string RepoA = "https://github.com/owner/repo-a";
    public const string RepoB = "https://dev.azure.com/org/proj/_git/repo-b";

    public static string Url(int number) => $"https://github.com/owner/specs/issues/{number}";

    public static ProjectItem Item(int number, string title, string body, string? status, string type = "Issue") =>
        new($"I_{number}", status, new ProjectItemContent(type, number, title, body, type == "DraftIssue" ? null : Url(number), "owner/specs"));

    public static ProjectItem Spec(string? status = ProjectStatus.Todo) =>
        Item(40, "The spec", "```yaml\nchild_specs:\n  - T1\n```\nThe spec body.\n", status);

    public static string TicketBody(string id, string codeRepo = RepoA, string[]? touches = null, string[]? dependsOn = null, string? parentSpec = SpecUrl)
    {
        var yaml = $"id: {id}\nkey: \"#5{id[1..]}\"\n" +
                   (parentSpec is null ? "" : $"parent_spec: {parentSpec}\n") +
                   $"depends_on: [{string.Join(", ", dependsOn ?? [])}]\ncode_repo: {codeRepo}\nstart_branch: main\n" +
                   (touches is null ? "" : $"touches: [{string.Join(", ", touches)}]\n");
        return $"```yaml\n{yaml}```\n\n### What are we building?\nThe {id} body.\n";
    }

    /// <summary>Ticket T&lt;n&gt; is issue 50 + n.</summary>
    public static ProjectItem Ticket(string id, string? status = ProjectStatus.Ready, string codeRepo = RepoA, string[]? touches = null,
        string[]? dependsOn = null, string? title = null, string? parentSpec = SpecUrl) =>
        Item(50 + int.Parse(id[1..]), $"{id} — {title ?? $"Do {id}"}", TicketBody(id, codeRepo, touches, dependsOn, parentSpec), status);

    public static OpenJob Job(string id, JobStage stage, string codeRepo = RepoA, params string[] touches) =>
        new(id, $"https://github.com/owner/other/issues/{id}", codeRepo, touches, stage);
}

// Ticket 26: eligibility, slots and touches, decided from an in-memory Project and board of open jobs.
[Trait("Category", "Unit")]
public sealed class SchedulerRulesTests
{
    private static SchedulerDecision Decide(ProjectItem item, IReadOnlyList<ProjectItem> others, IReadOnlyList<OpenJob>? jobs = null,
        bool open = true, int limit = 3) =>
        SchedulerRules.Evaluate(item, open, [SchedulerBoard.Spec(), item, .. others], jobs ?? [], limit);

    private static SchedulerDecision Decide(ProjectItem item, IReadOnlyList<OpenJob>? jobs = null, bool open = true, int limit = 3) =>
        Decide(item, [], jobs, open, limit);

    // --- table 2: not eligible, no job ---------------------------------------------------------

    [Fact]
    public void Invalid_yaml_goes_to_Needs_human_with_invalid_ticket_yaml()
    {
        var item = SchedulerBoard.Item(51, "T1 — Broken", "```yaml\nid: [T1\n```\n", ProjectStatus.Ready);
        Assert.Equal(IssueParser.InvalidTicketYaml, Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(item)).Reason);
    }

    [Fact]
    public void No_id_goes_to_Needs_human_with_invalid_ticket_yaml()
    {
        var item = SchedulerBoard.Item(51, "T1 — No id", "```yaml\nparent_spec: x\n```\n", ProjectStatus.Ready);
        Assert.Equal(IssueParser.InvalidTicketYaml, Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(item)).Reason);
    }

    [Fact]
    public void No_yaml_block_goes_to_Needs_human_with_invalid_ticket_yaml()
    {
        var item = SchedulerBoard.Item(51, "A plain issue", "Some text.", ProjectStatus.Ready);
        Assert.Equal(IssueParser.InvalidTicketYaml, Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(item)).Reason);
    }

    [Fact]
    public void Unknown_dependency_goes_to_Needs_human_with_the_unknown_id()
    {
        var t2 = SchedulerBoard.Ticket("T2", dependsOn: ["T1", "T30"]);
        var decision = Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(t2, [SchedulerBoard.Ticket("T1", ProjectStatus.Done)]));
        Assert.Equal(IssueParser.UnknownDependency("T30", SchedulerBoard.SpecUrl), decision.Reason);
        Assert.Contains("'T30'", decision.Reason);
    }

    [Fact]
    public void A_dependency_is_compared_whole_T3_is_no_T30()
    {
        var t2 = SchedulerBoard.Ticket("T2", dependsOn: ["T3"]);
        var decision = Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(t2, [SchedulerBoard.Ticket("T30", ProjectStatus.Done)]));
        Assert.Contains("'T3'", decision.Reason);
    }

    [Fact]
    public void A_ticket_depending_on_itself_goes_to_Needs_human()
    {
        var t1 = SchedulerBoard.Ticket("T1", dependsOn: ["T1"]);
        Assert.Equal(IssueParser.DependsOnItself, Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(t1)).Reason);
    }

    [Fact]
    public void A_HUMAN_ticket_at_Ready_is_ignored()
    {
        var item = SchedulerBoard.Ticket("T1", title: "[HUMAN] Approve the change");
        Assert.IsType<SchedulerDecision.Human>(Decide(item));
    }

    [Fact]
    public void A_HUMAN_ticket_with_broken_yaml_is_still_ignored_not_sent_to_Needs_human()
    {
        var item = SchedulerBoard.Item(51, "T1 — [HUMAN] Sign", "no yaml", ProjectStatus.Ready);
        Assert.IsType<SchedulerDecision.Human>(Decide(item));
    }

    [Fact]
    public void A_spec_issue_at_Ready_is_never_started()
    {
        var spec = SchedulerBoard.Item(40, "The spec", "```yaml\nchild_specs:\n  - T1\n```\n", ProjectStatus.Ready);
        Assert.IsType<SchedulerDecision.SpecIssue>(SchedulerRules.Evaluate(spec, true, [spec], [], 3));
    }

    [Fact]
    public void A_closed_issue_at_Ready_is_ignored_even_with_invalid_yaml()
    {
        Assert.IsType<SchedulerDecision.Closed>(Decide(SchedulerBoard.Ticket("T1"), open: false));
        Assert.IsType<SchedulerDecision.Closed>(Decide(SchedulerBoard.Item(51, "T1 — Broken", "no yaml", ProjectStatus.Ready), open: false));
    }

    [Fact]
    public void A_dependency_not_Done_waits_and_is_reported_with_the_dependencies()
    {
        var t2 = SchedulerBoard.Ticket("T2", dependsOn: ["T1"]);
        var waiting = Assert.IsType<SchedulerDecision.Waiting>(Decide(t2, [SchedulerBoard.Ticket("T1", ProjectStatus.InProgress)]));
        Assert.Equal([new DependencyStatus("T1", SchedulerBoard.Url(51), ProjectStatus.InProgress)], waiting.Dependencies);
    }

    [Theory]
    [InlineData(ProjectStatus.Todo)]
    [InlineData(ProjectStatus.InProgress)]
    [InlineData(null)]
    public void A_ticket_not_Ready_is_not_started(string? status)
    {
        Assert.Equal(status, Assert.IsType<SchedulerDecision.NotReady>(Decide(SchedulerBoard.Ticket("T1", status))).Status);
    }

    [Fact]
    public void A_draft_issue_or_a_pull_request_is_no_ticket()
    {
        var draft = SchedulerBoard.Item(51, "T1 — Draft", SchedulerBoard.TicketBody("T1"), ProjectStatus.Ready, "DraftIssue");
        var pr = SchedulerBoard.Item(52, "T2 — PR", SchedulerBoard.TicketBody("T2"), ProjectStatus.Ready, "PullRequest");
        Assert.IsType<SchedulerDecision.NotAnIssue>(Decide(draft));
        Assert.IsType<SchedulerDecision.NotAnIssue>(Decide(pr));
    }

    [Fact]
    public void A_ticket_without_its_spec_goes_to_Needs_human()
    {
        var orphan = SchedulerBoard.Ticket("T1", parentSpec: null);
        Assert.Equal("parent_spec is missing from the ticket", Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(orphan)).Reason);

        var lost = SchedulerBoard.Ticket("T1", parentSpec: "https://github.com/owner/specs/issues/99");
        Assert.Contains("is not in the Project", Assert.IsType<SchedulerDecision.NeedsHuman>(Decide(lost)).Reason);
    }

    [Fact]
    public void A_ticket_with_an_open_job_is_never_started_again()
    {
        var t1 = SchedulerBoard.Ticket("T1");
        var job = new OpenJob("001-t1-do-t1", SchedulerBoard.Url(51), SchedulerBoard.RepoA, ["src/"], JobStage.Pr);
        Assert.Equal("001-t1-do-t1", Assert.IsType<SchedulerDecision.HasOpenJob>(Decide(t1, [job])).JobId);
    }

    [Fact]
    public void A_ticket_whose_job_is_done_or_cancelled_can_start_again()
    {
        var t1 = SchedulerBoard.Ticket("T1", touches: ["src/"]);
        // OpenJobs never holds a closed job; the rules ignore one anyway.
        var done = new OpenJob("001-t1-do-t1", SchedulerBoard.Url(52), SchedulerBoard.RepoA, ["src/"], JobStage.Done);
        var cancelled = new OpenJob("002-t1-do-t1", SchedulerBoard.Url(53), SchedulerBoard.RepoA, ["src/"], JobStage.Cancelled);
        Assert.IsType<SchedulerDecision.Eligible>(Decide(t1, [done, cancelled]));
    }

    // --- dependencies ---------------------------------------------------------------------------

    [Fact]
    public void One_dependency_Done_and_one_In_Review_waits()
    {
        var t3 = SchedulerBoard.Ticket("T3", dependsOn: ["T1", "T2"]);
        var waiting = Assert.IsType<SchedulerDecision.Waiting>(Decide(t3,
            [SchedulerBoard.Ticket("T1", ProjectStatus.Done), SchedulerBoard.Ticket("T2", ProjectStatus.InReview)]));
        Assert.Equal(["T2"], waiting.NotDone.Select(d => d.DependsOn));
    }

    [Fact]
    public void Both_dependencies_Done_is_eligible_with_the_dependencies_for_spec_md()
    {
        var t3 = SchedulerBoard.Ticket("T3", dependsOn: ["T1", "T2"]);
        var eligible = Assert.IsType<SchedulerDecision.Eligible>(Decide(t3,
            [SchedulerBoard.Ticket("T1", ProjectStatus.Done), SchedulerBoard.Ticket("T2", ProjectStatus.Done, title: "[HUMAN] Sign off")]));

        Assert.Equal(SchedulerBoard.Url(53), eligible.Request.TicketUrl);
        Assert.Equal(SchedulerBoard.SpecUrl, eligible.Request.SpecUrl);
        Assert.Equal("The spec", eligible.Request.SpecTitle);
        Assert.StartsWith("```yaml\nchild_specs:", eligible.Request.SpecBody);
        Assert.Equal(
            [
                new JobDependency("T1", SchedulerBoard.Url(51), "#51", "Do T1", "T1 - Do T1 (#51)", "Status Done"),
                new JobDependency("T2", SchedulerBoard.Url(52), "#52", "[HUMAN] Sign off", null, "Status Done"),
            ],
            eligible.Request.Dependencies);
    }

    [Fact]
    public void A_HUMAN_dependency_not_Done_waits()
    {
        var t2 = SchedulerBoard.Ticket("T2", dependsOn: ["T1"]);
        Assert.IsType<SchedulerDecision.Waiting>(Decide(t2, [SchedulerBoard.Ticket("T1", ProjectStatus.Todo, title: "[HUMAN] Sign off")]));
    }

    [Fact]
    public void A_dependency_is_Done_by_its_Status_only()
    {
        // Closed issue, merged PR, whatever: only the Status says Done (trap of §11).
        var t2 = SchedulerBoard.Ticket("T2", dependsOn: ["T1"]);
        Assert.IsType<SchedulerDecision.Waiting>(Decide(t2, [SchedulerBoard.Ticket("T1", null)]));
        Assert.IsType<SchedulerDecision.Eligible>(Decide(t2, [SchedulerBoard.Ticket("T1", ProjectStatus.Done)]));
    }

    // --- slots ----------------------------------------------------------------------------------

    [Fact]
    public void Three_running_jobs_in_two_repositories_make_the_ticket_busy()
    {
        OpenJob[] jobs =
        [
            SchedulerBoard.Job("a", JobStage.Build, SchedulerBoard.RepoA, "src/a/"),
            SchedulerBoard.Job("b", JobStage.Review, SchedulerBoard.RepoA, "src/b/"),
            SchedulerBoard.Job("c", JobStage.Rework, SchedulerBoard.RepoB, "src/c/"),
        ];
        var busy = Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/t1/"]), jobs));
        Assert.Contains("parallel-jobs limit of 3", busy.Reason);
    }

    [Fact]
    public void One_of_them_at_pr_frees_a_slot()
    {
        OpenJob[] jobs =
        [
            SchedulerBoard.Job("a", JobStage.Build, SchedulerBoard.RepoA, "src/a/"),
            SchedulerBoard.Job("b", JobStage.Pr, SchedulerBoard.RepoA, "src/b/"),
            SchedulerBoard.Job("c", JobStage.Rework, SchedulerBoard.RepoB, "src/c/"),
        ];
        Assert.IsType<SchedulerDecision.Eligible>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/t1/"]), jobs));
    }

    [Theory]
    [InlineData("Created")]
    [InlineData("Build")]
    [InlineData("Review")]
    [InlineData("Rework")]
    [InlineData("Approve")]
    public void Each_running_stage_takes_a_slot(string name)
    {
        var stage = Enum.Parse<JobStage>(name);
        OpenJob[] jobs = [SchedulerBoard.Job("a", stage, SchedulerBoard.RepoB, "x/")];
        Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/"]), jobs, limit: 1));
    }

    [Theory]
    [InlineData("Pr")]
    [InlineData("NeedsHuman")]
    [InlineData("Blocked")]
    public void Pr_needs_human_and_blocked_take_no_slot_but_hold_their_files(string name)
    {
        var stage = Enum.Parse<JobStage>(name);
        var t1 = SchedulerBoard.Ticket("T1", touches: ["src/a.cs"]);
        Assert.IsType<SchedulerDecision.Eligible>(Decide(t1, [SchedulerBoard.Job("a", stage, SchedulerBoard.RepoA, "docs/")], limit: 1));
        Assert.IsType<SchedulerDecision.Busy>(Decide(t1, [SchedulerBoard.Job("a", stage, SchedulerBoard.RepoA, "src/")], limit: 1));
    }

    // --- touches --------------------------------------------------------------------------------

    [Fact]
    public void The_same_path_in_the_same_repository_is_busy()
    {
        var busy = Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/a.cs"]),
            [SchedulerBoard.Job("007-t9-other", JobStage.Build, SchedulerBoard.RepoA, "src/a.cs")]));
        Assert.Equal("touches overlap job 007-t9-other: src/a.cs", busy.Reason);
    }

    [Fact]
    public void A_folder_covers_what_is_under_it()
    {
        Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/a/b.cs"]),
            [SchedulerBoard.Job("a", JobStage.Build, SchedulerBoard.RepoA, "src/a/")]));
    }

    [Fact]
    public void The_same_repository_under_another_remote_form_is_the_same_repository()
    {
        Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/a.cs"]),
            [SchedulerBoard.Job("a", JobStage.Pr, "git@github.com:Owner/Repo-A.git", "src/a.cs")]));
    }

    [Fact]
    public void The_same_path_in_another_repository_is_eligible()
    {
        Assert.IsType<SchedulerDecision.Eligible>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/a.cs"]),
            [SchedulerBoard.Job("a", JobStage.Build, SchedulerBoard.RepoB, "src/a.cs")]));
    }

    [Fact]
    public void A_ticket_with_no_touches_runs_alone_in_its_repository_only()
    {
        var t1 = SchedulerBoard.Ticket("T1");
        Assert.IsType<SchedulerDecision.Busy>(Decide(t1, [SchedulerBoard.Job("a", JobStage.NeedsHuman, SchedulerBoard.RepoA, "docs/")]));
        Assert.IsType<SchedulerDecision.Eligible>(Decide(t1, [SchedulerBoard.Job("a", JobStage.Build, SchedulerBoard.RepoB, "docs/")]));
        Assert.IsType<SchedulerDecision.Eligible>(Decide(t1));
    }

    [Fact]
    public void An_open_job_with_no_touches_holds_its_whole_repository()
    {
        var t1 = SchedulerBoard.Ticket("T1", touches: ["src/a.cs"]);
        Assert.IsType<SchedulerDecision.Busy>(Decide(t1, [SchedulerBoard.Job("a", JobStage.Pr, SchedulerBoard.RepoA)]));
    }

    [Fact]
    public void A_ticket_being_started_holds_its_files_and_its_slot()
    {
        var starting = new OpenJob(null, SchedulerBoard.Url(52), SchedulerBoard.RepoA, ["src/"], JobStage.Created);
        var busy = Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["src/a.cs"]), [starting]));
        Assert.Contains("the job being created for", busy.Reason);
        Assert.IsType<SchedulerDecision.Busy>(Decide(SchedulerBoard.Ticket("T1", touches: ["docs/"]), [starting], limit: 1));
        Assert.Null(Assert.IsType<SchedulerDecision.HasOpenJob>(Decide(SchedulerBoard.Ticket("T2"), [starting])).JobId);
    }
}

// Ticket 26: the scheduler against a real PostgreSQL (Testcontainers), real git on a bare origin and the Project
// in memory (FakeProject, ticket 21).
[Trait("Category", "Integration")]
public sealed class SchedulerIntegrationTests : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly PostgresFixture _postgres;
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-scheduler-").FullName;
    private readonly string _codeRepo;
    private readonly string _otherRepo;
    private readonly JidotaPaths _paths;
    private readonly GitHost _git;
    private readonly FakeProject _github = new();
    private readonly ListLogger<Scheduler> _log = new();

    public SchedulerIntegrationTests(PostgresFixture postgres)
    {
        _postgres = postgres;
        _paths = new JidotaPaths(Path.Combine(_root, "data"));
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        _git = new GitHost(runner, retry, new GitFolders(_paths.DefaultClonesFolder, _paths.WorktreesFolder));
        _codeRepo = Origin("repo");
        _otherRepo = Origin("other");
        _github.Items.Add(SchedulerBoard.Spec());
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    // A bare origin at <tmp>/remote/github.com/owner/<name>.git, a code_repo the git host accepts, with one commit on main.
    private string Origin(string name)
    {
        var origin = Path.Combine(_root, "remote", "github.com", "owner", name + ".git");
        var seed = Path.Combine(_root, "seed-" + name);
        Git(_root, "init", "--bare", "--initial-branch=main", origin);
        Git(_root, "init", "--initial-branch=main", seed);
        File.WriteAllText(Path.Combine(seed, "README.md"), "first\n");
        Git(seed, "add", "README.md");
        Git(seed, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", "first");
        Git(seed, "push", "-q", origin.Replace('\\', '/'), "main");
        return origin.Replace('\\', '/');
    }

    private static void Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {stderr}");
    }

    private async Task<(JidotaDatabase Database, Scheduler Scheduler)> SetUpAsync(int parallelJobs = 3)
    {
        var database = new JidotaDatabase(await _postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var status = new StatusWriter(_github, new GitHubProject("owner", 2), database, NullLogger<StatusWriter>.Instance);
        var creation = new JobCreation(_git, database, status, _paths, NullLogger<JobCreation>.Instance);
        var config = new JidotaConfig
        {
            Project = "owner/2", IssuesRepository = "owner/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
            ParallelJobs = parallelJobs,
        };
        return (database, new Scheduler(creation, _github, database, status, config, _log));
    }

    private static async Task<List<Job>> JobsAsync(JidotaDatabase database)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync();
    }

    private ProjectItem Add(ProjectItem item)
    {
        _github.Items.Add(item);
        return item;
    }

    [Fact]
    public async Task Twenty_concurrent_start_requests_for_the_same_ticket_create_one_job()
    {
        var (database, scheduler) = await SetUpAsync();
        var t1 = Add(SchedulerBoard.Ticket("T1", codeRepo: _codeRepo, touches: ["src/"]));
        IReadOnlyList<ProjectItem> items = [.. _github.Items];

        var decisions = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() => scheduler.StartAsync(t1, items))));

        var started = Assert.Single(decisions.OfType<SchedulerDecision.Started>());
        Assert.Equal(19, decisions.OfType<SchedulerDecision.HasOpenJob>().Count());
        var job = Assert.Single(await JobsAsync(database));
        Assert.Equal(started.Job.Id, job.Id);
        Assert.Equal(JobStage.Build, job.Stage);
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SchedulerBoard.Url(51)));
    }

    [Fact]
    public async Task A_poll_starts_eligible_tickets_in_Project_order_up_to_the_limit()
    {
        var (database, scheduler) = await SetUpAsync(parallelJobs: 2);
        Add(SchedulerBoard.Ticket("T3", codeRepo: _codeRepo, touches: ["src/c/"]));
        Add(SchedulerBoard.Ticket("T1", codeRepo: _codeRepo, touches: ["src/a/"]));
        Add(SchedulerBoard.Ticket("T2", codeRepo: _otherRepo, touches: ["src/b/"]));
        Add(SchedulerBoard.Ticket("T4", ProjectStatus.Todo, codeRepo: _codeRepo, touches: ["src/d/"]));

        var decisions = await scheduler.ScheduleAsync([.. _github.Items]);

        Assert.Collection(decisions,
            d => Assert.IsType<SchedulerDecision.Started>(d),
            d => Assert.IsType<SchedulerDecision.Started>(d),
            d => Assert.Contains("parallel-jobs limit of 2", Assert.IsType<SchedulerDecision.Busy>(d).Reason));
        Assert.Equal(["001-t3-do-t3", "002-t1-do-t1"], (await JobsAsync(database)).Select(j => j.Id));
        Assert.Equal(ProjectStatus.Ready, _github.StatusOf(SchedulerBoard.Url(52)));
    }

    [Fact]
    public async Task Overlapping_touches_in_one_repository_never_run_together_another_repository_does()
    {
        var (database, scheduler) = await SetUpAsync();
        Add(SchedulerBoard.Ticket("T1", codeRepo: _codeRepo, touches: ["src/"]));
        Add(SchedulerBoard.Ticket("T2", codeRepo: _codeRepo, touches: ["src/a.cs"]));
        Add(SchedulerBoard.Ticket("T3", codeRepo: _otherRepo, touches: ["src/a.cs"]));

        var decisions = await scheduler.ScheduleAsync([.. _github.Items]);

        Assert.IsType<SchedulerDecision.Started>(decisions[0]);
        Assert.Equal("touches overlap job 001-t1-do-t1: src/a.cs", Assert.IsType<SchedulerDecision.Busy>(decisions[1]).Reason);
        Assert.IsType<SchedulerDecision.Started>(decisions[2]);
        Assert.Equal(2, (await JobsAsync(database)).Count);
        Assert.Equal(ProjectStatus.Ready, _github.StatusOf(SchedulerBoard.Url(52)));
    }

    [Fact]
    public async Task Concurrent_polls_of_overlapping_tickets_start_one_of_them()
    {
        var (database, scheduler) = await SetUpAsync();
        var t1 = Add(SchedulerBoard.Ticket("T1", codeRepo: _codeRepo, touches: ["src/"]));
        var t2 = Add(SchedulerBoard.Ticket("T2", codeRepo: _codeRepo, touches: ["src/a.cs"]));
        IReadOnlyList<ProjectItem> items = [.. _github.Items];

        var decisions = await Task.WhenAll(
            Enumerable.Range(0, 10).Select(i => Task.Run(() => scheduler.StartAsync(i % 2 == 0 ? t1 : t2, items))));

        Assert.Single(decisions.OfType<SchedulerDecision.Started>());
        Assert.Single(await JobsAsync(database));
    }

    [Fact]
    public async Task Invalid_yaml_and_unknown_dependency_go_to_Needs_human_with_no_job()
    {
        var (database, scheduler) = await SetUpAsync();
        Add(SchedulerBoard.Item(51, "T1 — Broken", "```yaml\nid: [T1\n```\n", ProjectStatus.Ready));
        Add(SchedulerBoard.Ticket("T2", codeRepo: _codeRepo, dependsOn: ["T9"]));

        var decisions = await scheduler.ScheduleAsync([.. _github.Items]);

        Assert.Equal(IssueParser.InvalidTicketYaml, Assert.IsType<SchedulerDecision.NeedsHuman>(decisions[0]).Reason);
        Assert.Contains("'T9'", Assert.IsType<SchedulerDecision.NeedsHuman>(decisions[1]).Reason);
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(SchedulerBoard.Url(51)));
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(SchedulerBoard.Url(52)));
        Assert.Empty(await JobsAsync(database));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("'T9'"));
    }

    [Fact]
    public async Task HUMAN_spec_closed_and_waiting_tickets_are_left_as_they_are()
    {
        var (database, scheduler) = await SetUpAsync();
        _github.Items[0] = SchedulerBoard.Spec(ProjectStatus.Ready);
        Add(SchedulerBoard.Ticket("T1", codeRepo: _codeRepo, title: "[HUMAN] Sign off"));
        Add(SchedulerBoard.Ticket("T2", codeRepo: _codeRepo));
        _github.ClosedIssues.Add(SchedulerBoard.Url(52));
        Add(SchedulerBoard.Ticket("T3", codeRepo: _codeRepo, dependsOn: ["T1"]));

        var decisions = await scheduler.ScheduleAsync([.. _github.Items]);

        Assert.Collection(decisions,
            d => Assert.IsType<SchedulerDecision.SpecIssue>(d),
            d => Assert.IsType<SchedulerDecision.Human>(d),
            d => Assert.IsType<SchedulerDecision.Closed>(d),
            d => Assert.IsType<SchedulerDecision.Waiting>(d));
        Assert.Empty(_github.Writes);
        Assert.Empty(await JobsAsync(database));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("[HUMAN]") && e.Message.Contains(SchedulerBoard.Url(51)));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Information && e.Message.Contains("waits for its dependencies: T1"));
    }

    [Fact]
    public async Task A_ticket_whose_dependencies_are_Done_starts_with_them_in_spec_md()
    {
        var (database, scheduler) = await SetUpAsync();
        Add(SchedulerBoard.Ticket("T1", ProjectStatus.Done, codeRepo: _codeRepo));
        Add(SchedulerBoard.Ticket("T2", codeRepo: _codeRepo, dependsOn: ["T1"]));

        var started = Assert.IsType<SchedulerDecision.Started>(Assert.Single(await scheduler.ScheduleAsync([.. _github.Items])));

        var spec = await File.ReadAllTextAsync(Path.Combine(_paths.JobsFolder, started.Job.Id, "spec.md"));
        Assert.Contains($"| T1 | {SchedulerBoard.Url(51)} | #51 | Do T1 | T1 - Do T1 (#51) | Status Done |", spec);
        Assert.Single(await JobsAsync(database));
    }
}
