using System.Text.Json.Nodes;
using Jidota.Data;
using Jidota.Jobs;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Jidota.BranchToPr;

/// <summary>
/// A job of the jidota database as <c>collect</c> shows it, in place of a job of the factory board of
/// <c>branch_to_pr.py</c> (ticket 39): its commit subject, ticket, branch, and the <c>job</c> object of the JSON.
/// </summary>
/// <param name="Stage">The stored word of the stage (<c>build</c>, <c>needs-human</c>…).</param>
/// <param name="Rounds">One object per review round, in order: reviewer → verdict (<c>PASS</c>, <c>CHANGES</c>…).</param>
/// <param name="PullRequest">The last draft PR of the job, <c>{url, number, host}</c> as the board held it; <c>null</c> before one.</param>
internal sealed record BranchJob(string Id, string Subject, string TicketUrl, string Branch, string Stage, JsonArray Rounds, JsonObject? PullRequest);

/// <summary>The jobs to look a commit subject up in; <see cref="Missing"/> says why there are none to look in.</summary>
internal sealed record JobLookup(IReadOnlyList<BranchJob> Jobs, string? Missing)
{
    public static JobLookup None(string missing) => new([], missing);
}

/// <summary>Where <c>collect</c> reads the jobs: the database of <c>config.json</c>, or none (tests, no <c>jidota init</c>).</summary>
internal interface IJobSource
{
    Task<JobLookup> ReadAsync(CancellationToken cancellationToken);
}

/// <summary>
/// The jobs of the jidota database, oldest first, as the board listed them. A database that cannot be reached is a source
/// skipped, not an error (ticket 39, settled 2026-12-08): <c>collect</c> goes on with the other sources, as the script did
/// without a <c>board.json</c>.
/// </summary>
internal sealed class DatabaseJobSource(JidotaDatabase database) : IJobSource
{
    public async Task<JobLookup> ReadAsync(CancellationToken cancellationToken)
    {
        try
        {
            await using var db = database.CreateContext();
            var jobs = await db.Jobs.AsNoTracking().OrderBy(j => j.CreatedAt).ThenBy(j => j.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
            var rounds = (await db.ReviewRounds.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToLookup(r => r.JobId);
            var pullRequests = (await db.PullRequests.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
                .ToLookup(p => p.JobId);
            return new JobLookup([.. jobs.Select(job => ToBranchJob(job, rounds[job.Id], pullRequests[job.Id]))], null);
        }
        catch (Exception e) when (e is NpgsqlException or InvalidOperationException or TimeoutException)
        {
            // The message names the server, never the password (Invariant 11).
            return JobLookup.None($"the jidota database cannot be reached ({e.GetBaseException().Message})");
        }
    }

    internal static BranchJob ToBranchJob(Job job, IEnumerable<ReviewRound> rounds, IEnumerable<PullRequestRecord> pullRequests)
    {
        var verdicts = new JsonArray();
        foreach (var round in rounds.OrderBy(r => r.Number))
        {
            var entry = new JsonObject();
            foreach (var verdict in round.Verdicts)
                entry[verdict.Reviewer] = Word(JidotaDbContext.Words.Verdict, verdict.Verdict);
            verdicts.Add(entry);
        }
        var last = pullRequests.OrderBy(p => p.Id).LastOrDefault();
        // The host as the board wrote it: "github" or "ado".
        var pr = last is null
            ? null
            : new JsonObject { ["url"] = last.Url, ["number"] = last.Number, ["host"] = last.Host == PullRequestHost.GitHub ? "github" : "ado" };
        return new BranchJob(job.Id, JobNaming.CommitSubject(job), job.TicketUrl, job.Branch, Word(JidotaDbContext.Words.JobStage, job.Stage), verdicts, pr);
    }

    private static string Word<T>(Microsoft.EntityFrameworkCore.Storage.ValueConversion.ValueConverter<T, string> words, T value) =>
        (string)words.ConvertToProvider(value)!;
}

/// <summary>The sources of <c>config.json</c>, each skipped with its reason when it is missing (ticket 39, settled 2026-12-08).</summary>
internal static class TicketSourcesFromConfig
{
    public const string NoConfig = "no config.json: run `jidota init`";

    public static TicketSources Load(JidotaPaths paths)
    {
        JidotaConfig config;
        try
        {
            config = JidotaConfig.Load(paths);
        }
        catch (ConfigurationException e)
        {
            var missing = File.Exists(paths.ConfigFile) ? e.Message : NoConfig;
            return new TicketSources(new NoJobSource(missing), null, missing);
        }
        string? password;
        try
        {
            password = new Data.LocalSecrets(paths).ReadPostgresPassword();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException
                                      or System.Text.Json.JsonException)
        {
            return new TicketSources(new NoJobSource($"secrets.json cannot be read ({e.Message})"), config.IssuesRepository, null);
        }
        if (password is null)
            return new TicketSources(new NoJobSource("no PostgreSQL password in secrets.json: run `jidota init`"), config.IssuesRepository, null);
        // A short connect timeout: a stopped container answers at once, an unreachable host would hold collect 15 s.
        var connection = new NpgsqlConnectionStringBuilder(JidotaDatabase.ConnectionString(config.Postgres, password)) { Timeout = 5 }.ConnectionString;
        // collect only reads: nothing for a masker to mask.
        return new TicketSources(new DatabaseJobSource(new JidotaDatabase(connection, Recording.SecretSet.Empty)), config.IssuesRepository, null);
    }
}

/// <summary>No job to look in: <see cref="JobLookup.Missing"/> says why.</summary>
internal sealed class NoJobSource(string missing) : IJobSource
{
    public Task<JobLookup> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(JobLookup.None(missing));
}

/// <summary>A fixed list of jobs (tests).</summary>
internal sealed class ListedJobSource(IReadOnlyList<BranchJob> jobs) : IJobSource
{
    public Task<JobLookup> ReadAsync(CancellationToken cancellationToken) => Task.FromResult(new JobLookup(jobs, null));
}
