using Jidota.Data;
using Jidota.Recording;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Tests.Data;

// Ticket 14: every row is masked before it is written, whichever table and whichever caller.
[Trait("Category", "Integration")]
public sealed class DatabaseMaskingTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private const string Secret = "ghp_abcdefgh123";
    private const string JobId = "001-t1-first-job";

    private async Task<JidotaDatabase> MigratedAsync()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Of([Secret]));
        await database.MigrateAsync();
        return database;
    }

    private static Job NewJob() => new()
    {
        Id = JobId,
        TicketUrl = "https://github.com/owner/specs/issues/41",
        TicketId = "T1",
        Title = "First job",
        SpecUrl = "https://github.com/owner/specs/issues/40",
        SpecTitle = "The spec",
        CodeRepository = "https://github.com/owner/repo",
        StartBranch = "main",
        Branch = "factory/" + JobId,
        Worktree = "/data/jidota/worktrees/" + JobId,
        Touches = ["src/a/", $"config/{Secret}.json"],
        Diff = $"+GITHUB_TOKEN={Secret}",
        Commits = [new JobCommitEntry { Sha = "abc123", Subject = $"T1 - use {Secret}" }],
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow,
    };

    private static async Task<List<string>> TextOfAsync(JidotaDbContext db, string sql) =>
        await db.Database.SqlQueryRaw<string>(sql).ToListAsync();

    [Fact]
    public async Task Raw_lines_tool_calls_jobs_and_events_are_stored_masked()
    {
        var database = await MigratedAsync();
        long runId = 0;
        await database.InTransactionAsync(async (db, ct) =>
        {
            db.Jobs.Add(NewJob());
            var run = new AgentRun
            {
                JobId = JobId, Agent = "builder", SessionId = Guid.NewGuid(), StartRepository = "https://github.com/owner/repo",
                StartHead = "abc123", StartedAt = DateTimeOffset.UtcNow,
            };
            db.AgentRuns.Add(run);
            await db.SaveChangesAsync(ct);
            runId = run.Id;
            db.RunLines.Add(new RunLine { RunId = run.Id, Order = 1, Line = $$"""{"type":"user","content":"GITHUB_TOKEN={{Secret}}"}""" });
            db.ToolCalls.Add(new ToolCall
            {
                RunId = run.Id, Order = 1, ToolName = "Bash", Input = $$"""{"command":"echo {{Secret}}"}""", Result = Secret,
                StartedAt = DateTimeOffset.UtcNow,
            });
        });
        await database.TransitionAsync(new JobTransition { JobId = JobId, To = JobStage.NeedsHuman, Reason = $"push refused for {Secret}", Note = Secret });

        // A later update of a row is masked too.
        await database.InTransactionAsync(async (db, ct) =>
        {
            var line = await db.RunLines.SingleAsync(ct);
            line.Line = $"again {Secret}";
        });

        await using var check = database.CreateContext();
        var stored = new List<string>();
        stored.AddRange(await TextOfAsync(check, "SELECT line AS \"Value\" FROM run_lines"));
        stored.AddRange(await TextOfAsync(check, "SELECT input || ' ' || result AS \"Value\" FROM tool_calls"));
        stored.AddRange(await TextOfAsync(check, "SELECT diff || ' ' || reason || ' ' || array_to_string(touches, ',') || ' ' || commits::text AS \"Value\" FROM jobs"));
        stored.AddRange(await TextOfAsync(check, "SELECT coalesce(note, '') AS \"Value\" FROM job_events"));

        Assert.All(stored, text => Assert.DoesNotContain(Secret, text));
        Assert.Contains("again ***", stored);
        Assert.Contains(stored, t => t.Contains("""{"command":"echo ***"} ***""", StringComparison.Ordinal));
        Assert.Contains(stored, t => t.Contains("+GITHUB_TOKEN=*** push refused for *** src/a/,config/***.json", StringComparison.Ordinal));
        Assert.Contains(stored, t => t.Contains("T1 - use ***", StringComparison.Ordinal));
        Assert.Contains("***", stored);
        // Ids are not touched.
        Assert.Equal(JobId, (await check.Jobs.SingleAsync()).Id);
        Assert.Equal(runId, (await check.RunLines.SingleAsync()).RunId);
    }
}
