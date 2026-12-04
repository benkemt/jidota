using System.Reflection;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Jidota.Tests.Data;

/// <summary>
/// One PostgreSQL container for the class; every test gets its own empty database in it, so tests do
/// not see each other's rows or migrations.
/// </summary>
public sealed class PostgresFixture : IAsyncLifetime
{
    // The image of the tests only. The image of the JidoTa container is chosen by ticket 12 (§8.3).
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder("postgres:18-alpine").Build();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();

    public async Task<string> NewDatabaseAsync()
    {
        var name = "jidota_" + Guid.NewGuid().ToString("N");
        await using var admin = new NpgsqlConnection(_container.GetConnectionString());
        await admin.OpenAsync();
        await using (var create = new NpgsqlCommand($"CREATE DATABASE {name}", admin))
            await create.ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(_container.GetConnectionString()) { Database = name }.ConnectionString;
    }
}

// Ticket 11: schema, migrations, start check, instance lock, transitions.
[Trait("Category", "Integration")]
public sealed class DatabaseTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private async Task<JidotaDatabase> MigratedAsync()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        return database;
    }

    private static Job NewJob(string id = "001-t1-first-job") => new()
    {
        Id = id,
        TicketUrl = "https://github.com/owner/specs/issues/41",
        TicketId = "T1",
        Key = "#41",
        Title = "First job",
        SpecUrl = "https://github.com/owner/specs/issues/40",
        SpecTitle = "The spec",
        CodeRepository = "https://github.com/owner/repo",
        StartBranch = "main",
        Branch = "factory/" + id,
        Worktree = "/data/jidota/worktrees/" + id,
        Touches = ["src/a/", "README.md"],
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static Task AddAsync(JidotaDatabase database, Job job) =>
        database.InTransactionAsync((db, _) =>
        {
            db.Jobs.Add(job);
            return Task.CompletedTask;
        });

    private static async Task<List<string>> ColumnsAsync(JidotaDbContext db, string table) =>
        await db.Database.SqlQuery<string>(
            $"SELECT column_name AS \"Value\" FROM information_schema.columns WHERE table_schema = 'public' AND table_name = {table} ORDER BY column_name")
            .ToListAsync();

    [Fact]
    public async Task Migrations_apply_on_an_empty_database_and_a_second_apply_is_a_no_op()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        Assert.NotEmpty(await database.PendingMigrationsAsync());

        await database.MigrateAsync();
        Assert.Empty(await database.PendingMigrationsAsync());
        await using var db = database.CreateContext();
        var applied = (await db.Database.GetAppliedMigrationsAsync()).ToList();
        var tables = await db.Database.SqlQuery<string>(
            $"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public' ORDER BY table_name").ToListAsync();

        await database.MigrateAsync();

        Assert.Equal(applied, await db.Database.GetAppliedMigrationsAsync());
        Assert.Equal(tables, await db.Database.SqlQuery<string>(
            $"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public' ORDER BY table_name").ToListAsync());
    }

    [Fact]
    public async Task Every_table_and_field_of_the_ticket_exists_after_the_migrations()
    {
        var database = await MigratedAsync();
        await using var db = database.CreateContext();

        // The table of ticket 11, field by field, in the names of the schema.
        var expected = new Dictionary<string, string[]>
        {
            ["jobs"] =
            [
                "id", "ticket_url", "ticket_id", "key", "title", "spec_url", "spec_title", "code_repository",
                "start_branch", "branch", "worktree", "touches", "stage", "round", "reason", "pending_status",
                "builder_session_id", "diff", "commits", "test_counts", "outcome",
            ],
            ["job_events"] = ["job_id", "time", "kind", "from_stage", "to_stage", "who", "note"],
            ["review_rounds"] = ["job_id", "number", "verdicts", "human"],
            ["agent_runs"] =
            [
                "job_id", "agent", "round", "session_id", "model", "input_tokens", "output_tokens",
                "cache_creation_tokens", "cache_read_tokens", "total_cost_usd", "num_turns", "duration_ms",
                "duration_api_ms", "start_repository", "start_head", "start_clean", "attempt", "end_status",
            ],
            ["tool_calls"] = ["run_id", "seq", "tool_name", "input", "result", "succeeded", "started_at", "ended_at"],
            ["run_lines"] = ["run_id", "seq", "line"],
            ["pull_requests"] = ["job_id", "host", "number", "url", "state", "merge_commit"],
            ["job_work_items"] = ["job_id", "tracker", "item_id", "title"],
        };
        foreach (var (table, fields) in expected)
        {
            var columns = await ColumnsAsync(db, table);
            Assert.All(fields, field => Assert.Contains(field, columns));
        }

        // One job-id sequence across all repositories.
        var first = await database.NextJobSequenceAsync();
        var second = await database.NextJobSequenceAsync();
        Assert.Equal(first + 1, second);
    }

    [Fact]
    public async Task Stored_values_are_the_words_of_the_architecture()
    {
        var database = await MigratedAsync();
        await AddAsync(database, NewJob());
        await database.InTransactionAsync((db, _) =>
        {
            db.AgentRuns.Add(new AgentRun
            {
                JobId = "001-t1-first-job", Agent = "builder", SessionId = Guid.NewGuid(), StartRepository = "https://github.com/owner/repo",
                StartHead = "abc123", StartClean = true, EndStatus = RunEndStatus.PermissionDenied, StartedAt = DateTimeOffset.UtcNow,
            });
            db.ReviewRounds.Add(new ReviewRound
            {
                JobId = "001-t1-first-job", Number = 1,
                Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Pass }, new() { Reviewer = "code" }],
            });
            db.PullRequests.Add(new PullRequestRecord
            {
                JobId = "001-t1-first-job", Host = PullRequestHost.AzureDevOps, Number = 7,
                Url = "https://dev.azure.com/o/p/_git/r/pullrequest/7", State = PullRequestState.Merged, MergeCommit = "def456",
            });
            db.JobWorkItems.Add(new JobWorkItem { JobId = "001-t1-first-job", Tracker = Tracker.AzureDevOps, ItemId = "1234", Title = "Feature" });
            return Task.CompletedTask;
        });
        await database.TransitionAsync(new JobTransition { JobId = "001-t1-first-job", To = JobStage.NeedsHuman, Reason = "why" });

        await using var db = database.CreateContext();
        Assert.Equal("needs-human", await Scalar(db, "SELECT stage AS \"Value\" FROM jobs"));
        Assert.Equal("permission_denied", await Scalar(db, "SELECT end_status AS \"Value\" FROM agent_runs"));
        Assert.Equal("[\"PASS\", \"pending\"]", await Scalar(db, "SELECT jsonb_path_query_array(verdicts, '$[*].verdict')::text AS \"Value\" FROM review_rounds"));
        Assert.Equal("azure-devops merged", await Scalar(db, "SELECT host || ' ' || state AS \"Value\" FROM pull_requests"));
        Assert.Equal("azure-devops", await Scalar(db, "SELECT tracker AS \"Value\" FROM job_work_items"));
        Assert.Equal("{src/a/,README.md}", await Scalar(db, "SELECT touches::text AS \"Value\" FROM jobs"));

        var round = await db.ReviewRounds.SingleAsync();
        Assert.Equal([Verdict.Pass, Verdict.Pending], round.Verdicts.Select(v => v.Verdict));
    }

    private static Task<string> Scalar(JidotaDbContext db, string sql) =>
        db.Database.SqlQueryRaw<string>(sql).SingleAsync();

    [Fact]
    public async Task The_start_check_fails_on_a_database_with_a_pending_migration()
    {
        var connectionString = await postgres.NewDatabaseAsync();
        var database = new JidotaDatabase(connectionString, SecretSet.Empty);

        var refused = await Assert.ThrowsAsync<InstanceStartException>(() => database.StartInstanceAsync());
        Assert.Contains("pending migration", refused.Message);
        Assert.Contains("jidota init", refused.Message);

        // The refused start released the lock it had taken.
        await using (var again = await InstanceLock.TryAcquireAsync(connectionString))
            Assert.NotNull(again);

        await database.MigrateAsync();
        await using var started = await database.StartInstanceAsync();
    }

    [Fact]
    public async Task A_second_connection_cannot_take_the_advisory_lock_while_the_first_holds_it()
    {
        var connectionString = await postgres.NewDatabaseAsync();
        var database = new JidotaDatabase(connectionString, SecretSet.Empty);
        await database.MigrateAsync();

        var first = await InstanceLock.TryAcquireAsync(connectionString);
        Assert.NotNull(first);
        Assert.Null(await InstanceLock.TryAcquireAsync(connectionString));

        var refused = await Assert.ThrowsAsync<InstanceStartException>(() => database.StartInstanceAsync());
        Assert.Equal("another jidota instance is running", refused.Message);

        await first.DisposeAsync();
        await using var second = await InstanceLock.TryAcquireAsync(connectionString);
        Assert.NotNull(second);
    }

    [Fact]
    public async Task A_transition_commits_stage_event_and_status_to_write_together()
    {
        var database = await MigratedAsync();
        await AddAsync(database, NewJob());

        var written = await database.TransitionAsync(new JobTransition
        {
            JobId = "001-t1-first-job", To = JobStage.Build, StatusToWrite = "In Progress", Note = "started",
        });

        await using var db = database.CreateContext();
        var job = await db.Jobs.SingleAsync();
        Assert.Equal(JobStage.Build, job.Stage);
        Assert.Equal("In Progress", job.PendingStatus);
        var e = await db.JobEvents.SingleAsync();
        Assert.Equal(written.Id, e.Id);
        Assert.Equal((JobStage?)JobStage.Created, e.FromStage);
        Assert.Equal((JobStage?)JobStage.Build, e.ToStage);
        Assert.Equal((JobEventKind.Transition, "jidota", "started"), (e.Kind, e.Who, e.Note));

        // A transition with no Status to write keeps the one still pending; the round moves on.
        await database.TransitionAsync(new JobTransition { JobId = "001-t1-first-job", To = JobStage.Review, Round = 1 });
        await using var after = database.CreateContext();
        job = await after.Jobs.SingleAsync();
        Assert.Equal((JobStage.Review, 1, "In Progress"), (job.Stage, job.Round, job.PendingStatus));
        Assert.Equal(2, await after.JobEvents.CountAsync());
    }

    [Fact]
    public async Task A_transition_failing_after_the_job_event_writes_neither_the_stage_nor_the_event()
    {
        var database = await MigratedAsync();
        await AddAsync(database, NewJob());

        await Assert.ThrowsAsync<IOException>(() => database.TransitionAsync(
            new JobTransition { JobId = "001-t1-first-job", To = JobStage.Build, StatusToWrite = "In Progress" },
            (db, _) =>
            {
                // The event is already saved in the transaction when the failure comes.
                Assert.Equal(1, db.JobEvents.Count());
                throw new IOException("simulated failure");
            }));

        await using var check = database.CreateContext();
        var job = await check.Jobs.SingleAsync();
        Assert.Equal(JobStage.Created, job.Stage);
        Assert.Null(job.PendingStatus);
        Assert.Empty(await check.JobEvents.ToListAsync());
    }

    [Fact]
    public async Task Writes_of_the_same_transaction_are_committed_with_the_transition()
    {
        var database = await MigratedAsync();
        await AddAsync(database, NewJob());

        await database.TransitionAsync(
            new JobTransition { JobId = "001-t1-first-job", To = JobStage.Review, Round = 1 },
            (db, _) =>
            {
                db.ReviewRounds.Add(new ReviewRound { JobId = "001-t1-first-job", Number = 1, Verdicts = [new() { Reviewer = "code" }] });
                return Task.CompletedTask;
            });

        await using var check = database.CreateContext();
        Assert.Equal(1, await check.ReviewRounds.CountAsync());
    }

    [Fact]
    public async Task No_api_deletes_a_job_or_updates_or_deletes_a_job_event()
    {
        // The data API has no such method.
        var methods = typeof(JidotaDatabase).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly);
        Assert.DoesNotContain(methods, m => m.Name.Contains("Delete") || m.Name.Contains("Remove") || m.Name.Contains("UpdateEvent"));

        var database = await MigratedAsync();
        await AddAsync(database, NewJob());
        await database.TransitionAsync(new JobTransition { JobId = "001-t1-first-job", To = JobStage.Build });

        // Through the context: refused before anything reaches the database.
        await using (var db = database.CreateContext())
        {
            db.Jobs.Remove(await db.Jobs.SingleAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        await using (var db = database.CreateContext())
        {
            (await db.JobEvents.SingleAsync()).Note = "rewritten";
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }
        await using (var db = database.CreateContext())
        {
            db.JobEvents.Remove(await db.JobEvents.SingleAsync());
            await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
        }

        // Around the context (bulk operations): refused by the database.
        await using (var db = database.CreateContext())
        {
            await Assert.ThrowsAsync<PostgresException>(() => db.Jobs.ExecuteDeleteAsync());
            await Assert.ThrowsAsync<PostgresException>(() => db.JobEvents.ExecuteUpdateAsync(s => s.SetProperty(e => e.Note, "rewritten")));
            await Assert.ThrowsAsync<PostgresException>(() => db.JobEvents.ExecuteDeleteAsync());
        }

        await using var check = database.CreateContext();
        Assert.Equal(1, await check.Jobs.CountAsync());
        var kept = await check.JobEvents.SingleAsync();
        Assert.Null(kept.Note);
    }
}

[Trait("Category", "Unit")]
public sealed class DatabaseNamingTests
{
    [Theory]
    [InlineData("TotalCostUsd", "total_cost_usd")]
    [InlineData("DurationApiMs", "duration_api_ms")]
    [InlineData("Id", "id")]
    [InlineData("IX_jobs_Stage", "ix_jobs_stage")]
    public void Names_are_snake_case(string name, string expected) =>
        Assert.Equal(expected, JidotaDbContext.SnakeCase(name));

    [Fact]
    public void The_connection_string_carries_the_configured_database()
    {
        var connection = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" };
        var builder = new NpgsqlConnectionStringBuilder(JidotaDatabase.ConnectionString(connection, "secret-password"));
        Assert.Equal(("127.0.0.1", 5433, "jidota", "jidota", "secret-password"), (builder.Host, builder.Port, builder.Database, builder.Username, builder.Password));
    }
}
