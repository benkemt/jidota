using Jidota.Recording;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Jidota.Data;

/// <summary>
/// The JidoTa database (ARCHITECTURE.md §5): contexts, migrations, the start check of <c>serve</c>, the
/// job-id sequence and the unit of work of a transition. The connection string holds the password from
/// <c>secrets.json</c>: it is never logged nor put in a message (Invariant 11).
/// <para>
/// There is deliberately no method that deletes a job or updates a job event (§5); the context refuses
/// both anyway (<see cref="JidotaDbContext"/>).
/// </para>
/// <para>
/// Every row is masked by <paramref name="masker"/> before it is written (<see cref="MaskingInterceptor"/>,
/// ticket 14): no secret is stored, whichever module writes (Invariants 7 and 11).
/// </para>
/// </summary>
internal sealed class JidotaDatabase(string connectionString, ISecretMasker masker)
{
    /// <summary>Who writes jidota's own transitions in <c>job_events</c>.</summary>
    public const string Jidota = "jidota";

    public static string ConnectionString(PostgresConnection postgres, string password) =>
        new NpgsqlConnectionStringBuilder
        {
            Host = postgres.Host,
            Port = postgres.Port,
            Database = postgres.Database,
            Username = postgres.User,
            Password = password,
        }.ConnectionString;

    /// <summary>The database of <c>config.json</c>, with the password of <c>secrets.json</c>.</summary>
    public static JidotaDatabase From(JidotaConfig config, LocalSecrets secrets, ISecretMasker masker) =>
        new(ConnectionString(config.Postgres, secrets.ReadPostgresPassword()
            ?? throw new ConfigurationException("No PostgreSQL password in secrets.json: run `jidota init` first.")), masker);

    public JidotaDbContext CreateContext() =>
        new(new DbContextOptionsBuilder<JidotaDbContext>()
            .UseNpgsql(connectionString)
            .AddInterceptors(new MaskingInterceptor(masker))
            .Options);

    /// <summary>Applies the pending migrations; a database already up to date is left as is. Run by <c>jidota init</c> (ticket 13).</summary>
    public async Task MigrateAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>Migrations of this version of jidota not yet applied to the database.</summary>
    public async Task<IReadOnlyList<string>> PendingMigrationsAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateContext();
        return [.. await db.Database.GetPendingMigrationsAsync(cancellationToken)];
    }

    /// <summary>
    /// The start check of <c>serve</c> (§5 Schema, §7.4): takes the instance lock, then refuses a database
    /// behind its migrations. The lock is taken first, so that two instances starting together cannot
    /// both pass. The returned lock is held until disposed, for as long as the instance runs.
    /// </summary>
    /// <exception cref="InstanceStartException">Another instance holds the lock, or migrations are pending.</exception>
    public async Task<InstanceLock> StartInstanceAsync(CancellationToken cancellationToken = default)
    {
        var instanceLock = await InstanceLock.TryAcquireAsync(connectionString, cancellationToken)
            ?? throw new InstanceStartException("another jidota instance is running");
        try
        {
            var pending = await PendingMigrationsAsync(cancellationToken);
            if (pending.Count > 0)
                throw new InstanceStartException(
                    $"The database is behind this version of jidota ({pending.Count} pending migration(s): " +
                    $"{string.Join(", ", pending)}): run `jidota init` to apply them.");
            return instanceLock;
        }
        catch
        {
            await instanceLock.DisposeAsync();
            throw;
        }
    }

    /// <summary>The next value of the job-id sequence, one across all repositories (§5); never given twice.</summary>
    public async Task<long> NextJobSequenceAsync(CancellationToken cancellationToken = default)
    {
        await using var db = CreateContext();
        return await NextJobSequenceAsync(db, cancellationToken);
    }

    /// <summary>
    /// The next value of the job-id sequence, read on <paramref name="db"/>: on the connection of the caller's
    /// transaction (job creation, ticket 22). A sequence is not transactional: a value taken by a transaction
    /// that rolls back is not given again, which leaves a gap, never a duplicate.
    /// </summary>
    public static Task<long> NextJobSequenceAsync(JidotaDbContext db, CancellationToken cancellationToken = default) =>
        db.Database
            .SqlQueryRaw<long>($"SELECT nextval('{JidotaDbContext.JobSequence}') AS \"Value\"")
            .SingleAsync(cancellationToken);

    /// <summary>
    /// The unit of work: <paramref name="work"/> runs in one transaction, committed when it returns;
    /// nothing it saved is kept when it throws. The changes it leaves unsaved are saved before the commit.
    /// </summary>
    public async Task InTransactionAsync(Func<JidotaDbContext, CancellationToken, Task> work, CancellationToken cancellationToken = default)
    {
        await using var db = CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await work(db, cancellationToken);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
    }

    /// <summary>
    /// A transition of a job (§5 Integrity, Invariant 4): its stage, its job event and the Status to
    /// write are committed in one transaction, with whatever <paramref name="alsoInTransaction"/> writes
    /// (a review round, a PR…). Either all of it is in the database or none of it is. The Status itself
    /// is written to GitHub after this returns (ticket 21).
    /// </summary>
    /// <returns>The job event written.</returns>
    public async Task<JobEvent> TransitionAsync(
        JobTransition transition,
        Func<JidotaDbContext, CancellationToken, Task>? alsoInTransaction = null,
        CancellationToken cancellationToken = default)
    {
        JobEvent? written = null;
        await InTransactionAsync(async (db, ct) =>
        {
            // Row lock: two transitions of one job are applied one after the other, each from the stage
            // the other left.
            var job = await db.Jobs
                .FromSql($"SELECT * FROM jobs WHERE id = {transition.JobId} FOR UPDATE")
                .SingleOrDefaultAsync(ct)
                ?? throw new InvalidOperationException($"No job {transition.JobId}.");
            // Read under the row lock: a transition decided from a stage read earlier (the poller's PR state, ticket 27)
            // is not applied to a job a human action has moved meanwhile.
            if (transition.ExpectedStage is { } expected && job.Stage != expected)
                throw new StageChangedException(job.Id, expected, job.Stage);

            var now = DateTimeOffset.UtcNow;
            written = new JobEvent
            {
                JobId = job.Id,
                Time = now,
                Kind = transition.Kind,
                FromStage = job.Stage,
                ToStage = transition.To,
                Who = transition.Who,
                Note = transition.Note,
            };

            job.Stage = transition.To;
            if (transition.Round is { } round)
                job.Round = round;
            job.Reason = transition.Reason;
            // The job result (ticket 25): the outcome of a final transition, with its reason above; a job sent back to
            // work has none until it ends again. Each rework round counts, a human rework included.
            job.Outcome = OutcomeOf(transition.To);
            if (transition.To == JobStage.Rework)
                job.ReworkRounds++;
            // A transition with no Status to write keeps one still pending from an earlier failed write.
            if (transition.StatusToWrite is { } status)
                job.PendingStatus = status;
            job.UpdatedAt = now;

            db.JobEvents.Add(written);
            await db.SaveChangesAsync(ct);

            if (alsoInTransaction is not null)
                await alsoInTransaction(db, ct);
        }, cancellationToken);
        return written!;
    }

    /// <summary>
    /// The outcome of a job at <paramref name="stage"/> (ticket 25): done, needs-human, blocked and cancelled are the
    /// final transitions; any other stage means the job runs or waits for its PR, and has none.
    /// </summary>
    public static JobOutcome? OutcomeOf(JobStage stage) => stage switch
    {
        JobStage.Done => JobOutcome.Done,
        JobStage.NeedsHuman => JobOutcome.NeedsHuman,
        JobStage.Blocked => JobOutcome.Blocked,
        JobStage.Cancelled => JobOutcome.Cancelled,
        _ => null,
    };
}

/// <summary>What a transition changes on its job, and the event that records it.</summary>
internal sealed record JobTransition
{
    public required string JobId { get; init; }

    public required JobStage To { get; init; }

    /// <summary><see cref="JidotaDatabase.Jidota"/> for jidota's own transitions; the origin of a human action otherwise.</summary>
    public string Who { get; init; } = JidotaDatabase.Jidota;

    public JobEventKind Kind { get; init; } = JobEventKind.Transition;

    /// <summary>The new review round; absent keeps the job's round.</summary>
    public int? Round { get; init; }

    /// <summary>The reason of the new stage; replaces the job's reason (absent clears it).</summary>
    public string? Reason { get; init; }

    /// <summary>The Project Status the new stage calls for (ticket 21), stored as pending until written.</summary>
    public string? StatusToWrite { get; init; }

    public string? Note { get; init; }

    /// <summary>
    /// The stage the job must still be at; absent applies the transition from any stage. A job at another stage is left
    /// as it is, and <see cref="StageChangedException"/> thrown.
    /// </summary>
    public JobStage? ExpectedStage { get; init; }
}

/// <summary>A transition refused: its job is no longer at the stage it was decided from.</summary>
internal sealed class StageChangedException(string jobId, JobStage expected, JobStage actual)
    : Exception($"Job {jobId} is at {actual}, no longer at {expected}: the transition is not applied.")
{
    public JobStage Actual { get; } = actual;
}

/// <summary>
/// The PostgreSQL advisory lock that keeps one instance per machine (§7.4). Session-level: held by
/// one dedicated, unpooled connection for as long as the instance runs, and released when it is
/// disposed or when that connection ends (a crashed instance does not keep it).
/// </summary>
internal sealed class InstanceLock : IAsyncDisposable
{
    /// <summary>A constant key: "jidota" in ASCII. Any value works, as long as every version uses the same.</summary>
    public const long Key = 0x6A69646F7461;

    private readonly NpgsqlConnection _connection;

    private InstanceLock(NpgsqlConnection connection) => _connection = connection;

    /// <summary>The lock, or <c>null</c> when another session holds it.</summary>
    public static async Task<InstanceLock?> TryAcquireAsync(string connectionString, CancellationToken cancellationToken = default)
    {
        // Unpooled: closing a pooled connection keeps its session, and with it the lock, alive in the pool.
        var builder = new NpgsqlConnectionStringBuilder(connectionString) { Pooling = false };
        var connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = new NpgsqlCommand("SELECT pg_try_advisory_lock(@key)", connection);
            command.Parameters.AddWithValue("key", Key);
            if (await command.ExecuteScalarAsync(cancellationToken) is true)
                return new InstanceLock(connection);
        }
        catch
        {
            await connection.DisposeAsync();
            throw;
        }

        await connection.DisposeAsync();
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await using var command = new NpgsqlCommand("SELECT pg_advisory_unlock(@key)", _connection);
            command.Parameters.AddWithValue("key", Key);
            await command.ExecuteScalarAsync();
        }
        catch (NpgsqlException)
        {
            // The connection is gone: so is its session, and the lock with it.
        }
        await _connection.DisposeAsync();
    }
}

/// <summary><c>serve</c> refuses to start: another instance runs, or the database is behind its migrations.</summary>
internal sealed class InstanceStartException(string message) : Exception(message);

/// <summary>Applies the pending migrations of the database at a connection: the step of <c>jidota init</c> (ticket 13).</summary>
internal interface ISchemaMigrator
{
    Task MigrateAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default);
}

internal sealed class SchemaMigrator : ISchemaMigrator
{
    // Migrations write no row through the context: there is nothing for a masker to mask.
    public Task MigrateAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default) =>
        new JidotaDatabase(JidotaDatabase.ConnectionString(postgres, password), SecretSet.Empty).MigrateAsync(cancellationToken);
}
