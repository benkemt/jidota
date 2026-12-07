using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Tests.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Jobs;

// Ticket 21: which Status a ticket and its spec must have for a job. Table-driven.
[Trait("Category", "Unit")]
public sealed class StatusMappingTests
{
    // Stages by name: JobStage is internal, and a public theory cannot take it.
    public static TheoryData<string, string> Table => new()
    {
        { nameof(JobStage.Created), ProjectStatus.InProgress },
        { nameof(JobStage.Build), ProjectStatus.InProgress },
        { nameof(JobStage.Review), ProjectStatus.InProgress },
        { nameof(JobStage.Rework), ProjectStatus.InProgress },
        { nameof(JobStage.Approve), ProjectStatus.InProgress },
        { nameof(JobStage.Pr), ProjectStatus.InReview },
        { nameof(JobStage.Blocked), ProjectStatus.NeedsHuman },
        { nameof(JobStage.NeedsHuman), ProjectStatus.NeedsHuman },
        { nameof(JobStage.Cancelled), ProjectStatus.Todo },
        { nameof(JobStage.Done), ProjectStatus.Done },
    };

    [Theory]
    [MemberData(nameof(Table))]
    public void Each_stage_maps_to_the_Status_of_the_table(string stage, string status) =>
        Assert.Equal(status, StatusMapping.TicketStatus(Enum.Parse<JobStage>(stage)));

    [Fact]
    public void The_table_covers_every_stage() =>
        Assert.Equal(Enum.GetValues<JobStage>().Order(), Table.Select(row => Enum.Parse<JobStage>((string)row[0])).Order());

    [Fact]
    public void No_stage_other_than_done_maps_to_Done()
    {
        foreach (var stage in Enum.GetValues<JobStage>().Where(s => s != JobStage.Done))
            Assert.NotEqual(ProjectStatus.Done, StatusMapping.TicketStatus(stage));
    }

    [Fact]
    public void A_Status_option_name_init_adds_is_the_name_the_writer_writes()
    {
        Assert.Equal(ProjectStatus.InReview, global::Jidota.Cli.Init.StatusOptions.InReview);
        Assert.Equal(ProjectStatus.NeedsHuman, global::Jidota.Cli.Init.StatusOptions.NeedsHuman);
        Assert.Equal(ProjectStatus.InProgress, global::Jidota.Cli.Init.StatusOptions.InProgress);
    }

    // Spec rules, with 3 tickets: the third is a [HUMAN] ticket, set by hand.
    public static TheoryData<string?, string?, string?, string?> Spec => new()
    {
        // none started: the spec is left as it is (never set to Ready).
        { ProjectStatus.Ready, ProjectStatus.Todo, ProjectStatus.Todo, null },
        { null, null, null, null },
        // one started.
        { ProjectStatus.InProgress, ProjectStatus.Ready, ProjectStatus.Todo, ProjectStatus.InProgress },
        { ProjectStatus.InReview, ProjectStatus.Todo, ProjectStatus.Todo, ProjectStatus.InProgress },
        { ProjectStatus.NeedsHuman, ProjectStatus.Todo, ProjectStatus.Todo, ProjectStatus.InProgress },
        { ProjectStatus.Done, ProjectStatus.Todo, ProjectStatus.Todo, ProjectStatus.InProgress },
        // all Done.
        { ProjectStatus.Done, ProjectStatus.Done, ProjectStatus.Done, ProjectStatus.Done },
        // the [HUMAN] ticket not Done: not Done.
        { ProjectStatus.Done, ProjectStatus.Done, ProjectStatus.Todo, ProjectStatus.InProgress },
        { ProjectStatus.Done, ProjectStatus.Done, ProjectStatus.Ready, ProjectStatus.InProgress },
    };

    [Theory]
    [MemberData(nameof(Spec))]
    public void A_spec_is_In_Progress_at_its_first_started_ticket_and_Done_only_when_all_are_Done(
        string? first, string? second, string? human, string? expected) =>
        Assert.Equal(expected, StatusMapping.SpecStatus([first, second, human]));

    [Fact]
    public void A_spec_is_never_set_to_Ready()
    {
        string?[] all = [null, ProjectStatus.Todo, ProjectStatus.Ready, ProjectStatus.InProgress, ProjectStatus.InReview, ProjectStatus.NeedsHuman, ProjectStatus.Done];
        foreach (var a in all)
            foreach (var b in all)
                foreach (var c in all)
                    Assert.NotEqual(ProjectStatus.Ready, StatusMapping.SpecStatus([a, b, c]));
    }

    [Fact]
    public void A_missing_option_says_to_run_jidota_init()
    {
        var e = new StatusOptionMissingException(new GitHubProject("owner", 2), ProjectStatus.NeedsHuman);
        Assert.Contains("`jidota init`", e.Message);
        Assert.Contains("'Needs human'", e.Message);
    }
}

/// <summary>
/// The GitHub Project in memory: items with a Status, a Status field, and Status writes that can be made to
/// fail. Only what the Status writer calls is implemented.
/// </summary>
internal sealed class FakeProject : IGitHubHost
{
    public const string ProjectNodeId = "PVT_project";
    public const string FieldId = "PVTSSF_status";

    public Dictionary<string, string> Options { get; } = new()
    {
        [ProjectStatus.Todo] = "opt-todo",
        [ProjectStatus.Ready] = "opt-ready",
        [ProjectStatus.InProgress] = "opt-progress",
        [ProjectStatus.InReview] = "opt-review",
        [ProjectStatus.NeedsHuman] = "opt-human",
        [ProjectStatus.Done] = "opt-done",
    };

    public List<ProjectItem> Items { get; } = [];

    /// <summary>The writes done, in order: item id and option name.</summary>
    public List<(string ItemId, string Status)> Writes { get; } = [];

    /// <summary>How many of the next writes fail (as after the retries of ticket 07).</summary>
    public int FailingWrites { get; set; }

    /// <summary>Run before each write is applied: what the database holds at that moment is read there.</summary>
    public Func<Task>? BeforeWrite { get; set; }

    public string? StatusOf(string url)
    {
        lock (Items)
            return Items.Single(i => i.Content.Url == url).Status;
    }

    public void Add(string id, string url, string title, string body, string? status) =>
        Items.Add(new ProjectItem(id, status, new ProjectItemContent("Issue", int.Parse(url.Split('/')[^1]), title, body, url, "owner/specs")));

    public Task<string> ProjectIdAsync(GitHubProject project, CancellationToken cancellationToken = default) => Task.FromResult(ProjectNodeId);

    public Task<ProjectStatusField?> StatusFieldAsync(GitHubProject project, CancellationToken cancellationToken = default) =>
        Task.FromResult<ProjectStatusField?>(new ProjectStatusField(FieldId, new Dictionary<string, string>(Options)));

    /// <summary>Run before the items are read; what it throws is the read's failure (ticket 27).</summary>
    public Func<Task>? BeforeRead { get; set; }

    // Items is locked while read or written: the scheduler tests call the fake from several threads (ticket 26).
    public async Task<IReadOnlyList<ProjectItem>> ItemsAsync(GitHubProject project, CancellationToken cancellationToken = default)
    {
        if (BeforeRead is not null)
            await BeforeRead();
        lock (Items)
            return [.. Items];
    }

    public async Task WriteStatusAsync(string projectId, string itemId, string fieldId, string optionId, CancellationToken cancellationToken = default)
    {
        Assert.Equal(ProjectNodeId, projectId);
        Assert.Equal(FieldId, fieldId);
        if (BeforeWrite is not null)
            await BeforeWrite();
        if (FailingWrites > 0)
        {
            FailingWrites--;
            throw new CliFailureException(new CliFailure(CliFailureKind.Transient, "HTTP 502: Bad Gateway"));
        }

        var status = Options.Single(o => o.Value == optionId).Key;
        lock (Items)
        {
            var index = Items.FindIndex(i => i.Id == itemId);
            Items[index] = Items[index] with { Status = status };
            Writes.Add((itemId, status));
        }
    }

    public Task<IReadOnlyList<SingleSelectOption>> SingleSelectOptionsAsync(string fieldId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task UpdateSingleSelectOptionsAsync(string fieldId, IReadOnlyList<SingleSelectOption> options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    /// <summary>The issue URLs that are closed; every other issue of <see cref="Items"/> is open (ticket 26).</summary>
    public HashSet<string> ClosedIssues { get; } = [];

    public Task<GitHubIssue> IssueAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        ProjectItem item;
        lock (Items)
            item = Items.Single(i => i.Content.Repository == repository && i.Content.Number == number);
        var url = item.Content.Url!;
        return Task.FromResult(new GitHubIssue(number, item.Content.Title, item.Content.Body, ClosedIssues.Contains(url) ? "CLOSED" : "OPEN", url));
    }
    public Task<IReadOnlyList<GitHubIssue>> SubIssuesAsync(string repository, int number, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PullRequestRef?> FindOpenPullRequestAsync(string repository, string branch, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<PullRequestRef> CreateDraftPullRequestAsync(string repository, string startBranch, string branch, string subject, string body, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task UpdatePullRequestAsync(string repository, int number, string subject, string body, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    /// <summary>What <see cref="PullRequestStatusAsync"/> answers, per repository and number; open when not set (ticket 27).</summary>
    public Dictionary<(string Repo, int Number), PullRequestStatus> PullRequestStates { get; } = [];

    public Task<PullRequestStatus> PullRequestStatusAsync(string repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult(PullRequestStates.GetValueOrDefault((repository, number), new PullRequestStatus(PullRequestState.Open, null)));

    /// <summary>The PRs closed, by repository and number (ticket 29, cancel).</summary>
    public List<(string Repo, int Number)> ClosedPullRequests { get; } = [];

    public Task ClosePullRequestAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        lock (ClosedPullRequests)
            ClosedPullRequests.Add((repository, number));
        return Task.CompletedTask;
    }
}

// Ticket 21: the Status written to the Project after the database commit, and redone at the next poll.
[Trait("Category", "Integration")]
public sealed class StatusMappingWriterTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string SpecUrl = "https://github.com/owner/specs/issues/40";
    private const string T1Url = "https://github.com/owner/specs/issues/41";
    private const string T2Url = "https://github.com/owner/specs/issues/42";
    private const string HumanUrl = "https://github.com/owner/specs/issues/43";
    private const string Job1 = "001-t1-first";
    private const string Job2 = "002-t2-second";

    private readonly FakeProject _github = new();
    private readonly ListLogger _log = new();

    private static string TicketBody(string id) => $"```yaml\nid: {id}\nparent_spec: {SpecUrl}\ncode_repo: https://github.com/owner/repo\n```\n";

    // A spec with T1, T2 and a [HUMAN] ticket T3, every ticket Ready or Todo.
    private void SpecWithThreeTickets(string? humanStatus = ProjectStatus.Todo)
    {
        _github.Add("I_spec", SpecUrl, "The spec", "```yaml\nchild_specs:\n  - T1\n```\n", ProjectStatus.Todo);
        _github.Add("I_t1", T1Url, "T1 — First", TicketBody("T1"), ProjectStatus.Ready);
        _github.Add("I_t2", T2Url, "T2 — Second", TicketBody("T2"), ProjectStatus.Ready);
        _github.Add("I_t3", HumanUrl, "T3 — [HUMAN] Sign off", TicketBody("T3"), humanStatus);
        // An item of another spec, which the spec's rules ignore.
        _github.Add("I_other", "https://github.com/owner/specs/issues/99", "T1 — Other",
            "```yaml\nid: T1\nparent_spec: https://github.com/owner/specs/issues/98\n```\n", ProjectStatus.Todo);
    }

    private async Task<(JidotaDatabase Database, StatusWriter Writer)> SetUpAsync(params (string Id, string Url)[] jobs)
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        await database.InTransactionAsync((db, _) =>
        {
            foreach (var (id, url) in jobs)
                db.Jobs.Add(new Job
                {
                    Id = id, TicketUrl = url, TicketId = "T" + url[^1], Title = id, SpecUrl = SpecUrl, SpecTitle = "The spec",
                    CodeRepository = "https://github.com/owner/repo", StartBranch = "main", Branch = "factory/" + id,
                    Worktree = "/data/jidota/worktrees/" + id, CreatedAt = DateTimeOffset.UtcNow, UpdatedAt = DateTimeOffset.UtcNow,
                });
            return Task.CompletedTask;
        });
        return (database, new StatusWriter(_github, new GitHubProject("owner", 2), database, _log));
    }

    private static async Task<Job> JobAsync(JidotaDatabase database, string id)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == id);
    }

    private static Task MergedPrAsync(JidotaDbContext db, string jobId)
    {
        var number = int.Parse(jobId[..3]);
        db.PullRequests.Add(new PullRequestRecord
        {
            JobId = jobId, Host = PullRequestHost.GitHub, Number = number, Url = $"https://github.com/owner/repo/pull/{number}",
            State = PullRequestState.Merged, MergeCommit = "abc123",
        });
        return Task.CompletedTask;
    }

    [Fact]
    public async Task The_Status_is_written_after_the_commit_of_the_transition_and_the_spec_follows()
    {
        SpecWithThreeTickets();
        var (database, writer) = await SetUpAsync((Job1, T1Url));
        // At the moment of each write, the transition is already committed: read with another connection.
        var seenAtWrite = new List<(JobStage Stage, string? Pending)>();
        _github.BeforeWrite = async () =>
        {
            var job = await JobAsync(database, Job1);
            seenAtWrite.Add((job.Stage, job.PendingStatus));
        };

        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Build });

        Assert.Equal([("I_t1", ProjectStatus.InProgress), ("I_spec", ProjectStatus.InProgress)], _github.Writes);
        Assert.All(seenAtWrite, s => Assert.Equal((JobStage.Build, ProjectStatus.InProgress), s));
        var job = await JobAsync(database, Job1);
        Assert.Null(job.PendingStatus);
        Assert.Equal(ProjectStatus.Ready, _github.StatusOf(T2Url));
        Assert.Equal(ProjectStatus.Todo, _github.StatusOf("https://github.com/owner/specs/issues/99"));

        // A transition that keeps the Status writes nothing: the value is already right (§7.2).
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Review, Round = 1 });
        Assert.Equal(2, _github.Writes.Count);
        Assert.Null((await JobAsync(database, Job1)).PendingStatus);

        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Pr });
        Assert.Equal(ProjectStatus.InReview, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SpecUrl));
    }

    [Fact]
    public async Task A_failing_Status_write_leaves_Status_pending_and_the_next_poll_writes_it_and_clears_it()
    {
        SpecWithThreeTickets();
        var (database, writer) = await SetUpAsync((Job1, T1Url));
        _github.FailingWrites = 1;

        // The transition itself succeeds: committed, and not undone by the failed write.
        var written = await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.NeedsHuman, Reason = "escalated" });

        Assert.Equal(JobStage.NeedsHuman, written.ToStage);
        var job = await JobAsync(database, Job1);
        Assert.Equal(JobStage.NeedsHuman, job.Stage);
        Assert.Equal(ProjectStatus.NeedsHuman, job.PendingStatus);
        Assert.Equal(ProjectStatus.Ready, _github.StatusOf(T1Url));
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("left pending for the next poll"));

        // The next poll: the items it has just read.
        var cleared = await writer.WritePendingAsync(await _github.ItemsAsync(new GitHubProject("owner", 2)));

        Assert.Equal(1, cleared);
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SpecUrl));
        Assert.Null((await JobAsync(database, Job1)).PendingStatus);
        // Nothing left: a second poll writes nothing.
        Assert.Equal(0, await writer.WritePendingAsync());
    }

    [Fact]
    public async Task A_Status_pending_from_a_failed_write_is_kept_by_a_later_transition_and_its_own_Status_wins()
    {
        SpecWithThreeTickets();
        var (database, writer) = await SetUpAsync((Job1, T1Url));
        _github.FailingWrites = 2;

        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Build });
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Pr });
        Assert.Equal(ProjectStatus.InReview, (await JobAsync(database, Job1)).PendingStatus);

        Assert.Equal(1, await writer.WritePendingAsync());
        Assert.Equal(ProjectStatus.InReview, _github.StatusOf(T1Url));
        Assert.Null((await JobAsync(database, Job1)).PendingStatus);
    }

    [Fact]
    public async Task Done_is_written_only_for_a_merged_PR_and_the_spec_is_Done_when_all_its_tickets_are()
    {
        SpecWithThreeTickets(humanStatus: ProjectStatus.Todo);
        var (database, writer) = await SetUpAsync((Job1, T1Url), (Job2, T2Url));
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Pr });
        await writer.TransitionAsync(new JobTransition { JobId = Job2, To = JobStage.Pr });

        // Stage done with no merged PR stored: refused, never published, left pending.
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Done });
        Assert.Equal(ProjectStatus.InReview, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.Done, (await JobAsync(database, Job1)).PendingStatus);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("only when the PR is merged"));

        // Merged: the PR stored with the transition to done.
        await writer.TransitionAsync(new JobTransition { JobId = Job2, To = JobStage.Done }, (db, _) => MergedPrAsync(db, Job2));
        Assert.Equal(ProjectStatus.Done, _github.StatusOf(T2Url));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SpecUrl));

        // Job1's PR merged, stored later: the next poll writes its Done. The [HUMAN] ticket is still Todo,
        // so the spec is not Done.
        await database.InTransactionAsync((db, _) => MergedPrAsync(db, Job1));
        Assert.Equal(1, await writer.WritePendingAsync());
        Assert.Equal(ProjectStatus.Done, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SpecUrl));
        Assert.DoesNotContain(_github.Writes, w => w == ("I_spec", ProjectStatus.Done));
    }

    [Fact]
    public async Task The_last_ticket_Done_sets_the_spec_Done_with_the_HUMAN_ticket_Done()
    {
        SpecWithThreeTickets(humanStatus: ProjectStatus.Done);
        var (database, writer) = await SetUpAsync((Job1, T1Url), (Job2, T2Url));
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Pr });
        await writer.TransitionAsync(new JobTransition { JobId = Job2, To = JobStage.Pr });
        _github.FailingWrites = 2;
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Done }, (db, _) => MergedPrAsync(db, Job1));
        await writer.TransitionAsync(new JobTransition { JobId = Job2, To = JobStage.Done }, (db, _) => MergedPrAsync(db, Job2));

        // Both writes in one poll, from the items read once: the second sees the first's Done.
        Assert.Equal(2, await writer.WritePendingAsync(await _github.ItemsAsync(new GitHubProject("owner", 2))));

        Assert.Equal(ProjectStatus.Done, _github.StatusOf(T1Url));
        Assert.Equal(ProjectStatus.Done, _github.StatusOf(T2Url));
        Assert.Equal(ProjectStatus.Done, _github.StatusOf(SpecUrl));
    }

    [Fact]
    public async Task A_missing_Status_option_fails_with_a_message_naming_jidota_init_and_the_Status_stays_pending()
    {
        SpecWithThreeTickets();
        _github.Options.Remove(ProjectStatus.NeedsHuman);
        var (database, writer) = await SetUpAsync((Job1, T1Url));

        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Blocked, Reason = "build: no access" });

        Assert.Empty(_github.Writes);
        Assert.Equal(ProjectStatus.NeedsHuman, (await JobAsync(database, Job1)).PendingStatus);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("run `jidota init`"));

        var e = await Assert.ThrowsAsync<StatusOptionMissingException>(() => writer.WriteAsync(Job1));
        Assert.Equal(ProjectStatus.NeedsHuman, e.Option);
        Assert.Contains("run `jidota init`", e.Message);

        // Once init has added it, the next poll writes it.
        _github.Options[ProjectStatus.NeedsHuman] = "opt-human";
        Assert.Equal(1, await writer.WritePendingAsync());
        Assert.Equal(ProjectStatus.NeedsHuman, _github.StatusOf(T1Url));
    }

    [Fact]
    public async Task A_transition_given_another_Status_than_its_stage_calls_for_is_refused_before_anything_is_written()
    {
        SpecWithThreeTickets();
        var (database, writer) = await SetUpAsync((Job1, T1Url));

        await Assert.ThrowsAsync<ArgumentException>(() =>
            writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Pr, StatusToWrite = ProjectStatus.Done }));

        Assert.Equal(JobStage.Created, (await JobAsync(database, Job1)).Stage);
        Assert.Empty(_github.Writes);
    }

    [Fact]
    public async Task A_cancelled_job_puts_its_ticket_back_to_Todo()
    {
        SpecWithThreeTickets();
        var (_, writer) = await SetUpAsync((Job1, T1Url));
        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Build });

        await writer.TransitionAsync(new JobTransition { JobId = Job1, To = JobStage.Cancelled, Kind = JobEventKind.HumanAction, Who = "cli" });

        Assert.Equal(ProjectStatus.Todo, _github.StatusOf(T1Url));
        // The spec stays In Progress: jidota never moves it back to Ready.
        Assert.Equal(ProjectStatus.InProgress, _github.StatusOf(SpecUrl));
    }

    private sealed class ListLogger : ILogger<StatusWriter>
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => NullLogger.Instance.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception)));
    }
}
