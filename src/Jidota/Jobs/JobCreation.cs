using Jidota.Data;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>An eligible ticket to turn into a job, with what <c>spec.md</c> copies of it and of its spec.</summary>
/// <param name="Ticket">The ticket, parsed from its issue (ticket 05).</param>
/// <param name="TicketUrl">The ticket's issue URL.</param>
/// <param name="TicketBody">The ticket's issue body, copied raw into <c>spec.md</c>.</param>
/// <param name="SpecUrl">The parent spec's issue URL.</param>
/// <param name="SpecTitle">The parent spec's issue title.</param>
/// <param name="SpecBody">The parent spec's issue body, copied raw into <c>spec.md</c>.</param>
/// <param name="Dependencies">The <c>depends_on</c> tickets as the scheduler found them Done (ticket 26).</param>
internal sealed record JobRequest(
    TicketIssue Ticket,
    string TicketUrl,
    string TicketBody,
    string SpecUrl,
    string SpecTitle,
    string SpecBody,
    IReadOnlyList<JobDependency> Dependencies);

/// <summary>A request whose repository is cloned or fetched and whose <c>origin/&lt;start_branch&gt;</c> exists.</summary>
internal sealed record PreparedJob(JobRequest Request, string CodeRepo, string StartBranch);

/// <summary>What one step of the job creation decided.</summary>
internal abstract record JobCreationOutcome
{
    private JobCreationOutcome() { }

    /// <summary>The repository is ready: the job can be created (<see cref="JobCreation.CreateAsync"/>).</summary>
    public sealed record Prepared(PreparedJob Job) : JobCreationOutcome;

    /// <summary>The job is in the database, at stage <c>created</c>, its worktree added without checkout.</summary>
    public sealed record Created(PreparedJob From, Job Job) : JobCreationOutcome;

    /// <summary>No job: the ticket goes to Needs human, with the reason.</summary>
    public sealed record NeedsHuman(JobRequest Request, string Reason) : JobCreationOutcome;

    /// <summary>No job, and the ticket stays Ready: a host failed after its retries, the next poll tries again.</summary>
    public sealed record Deferred(JobRequest Request, string Reason) : JobCreationOutcome;
}

/// <summary>
/// Turns an eligible ticket into a job (ARCHITECTURE.md §4 The job state machine: created, §5, §7.4 Git;
/// ticket 22), in three steps, so the scheduler (ticket 26) holds its lock for the second one only:
/// <list type="number">
/// <item><see cref="PrepareAsync"/>: clone or fetch, check <c>origin/&lt;start_branch&gt;</c>;</item>
/// <item><see cref="CreateAsync"/>, in the caller's transaction, under its lock: job id, worktree added
/// without checkout, job row, its event and its Status to write;</item>
/// <item><see cref="AfterCommitAsync"/>, outside the lock: the Status written, the worktree filled,
/// <c>spec.md</c> written, then stage <c>build</c>.</item>
/// </list>
/// <see cref="RunAsync"/> chains the three in one transaction of its own.
/// </summary>
/// <remarks>
/// Every folder written is under <c>&lt;data&gt;/jidota/</c> (Invariant 9): the clone and the worktree through
/// the git host, which builds their paths there, the job folder through <see cref="JobFiles.JobFolder"/>.
/// </remarks>
internal sealed class JobCreation(
    IGitHost git,
    JidotaDatabase database,
    StatusWriter status,
    JidotaPaths paths,
    ILogger<JobCreation> logger,
    TimeProvider? clock = null)
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>A ticket value put in a log line is cut to this length (§9.2: logged truncated).</summary>
    private const int LoggedValueLength = 200;

    /// <summary>The three steps in a row, the second in a transaction of its own (no scheduler lock).</summary>
    public async Task<JobCreationOutcome> RunAsync(JobRequest request, CancellationToken cancellationToken = default)
    {
        var outcome = await PrepareAsync(request, cancellationToken).ConfigureAwait(false);
        if (outcome is JobCreationOutcome.Prepared prepared)
            await database.InTransactionAsync(async (db, ct) => outcome = await CreateAsync(db, prepared.Job, ct).ConfigureAwait(false),
                cancellationToken).ConfigureAwait(false);
        return await AfterCommitAsync(outcome, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Steps 1 and 2: clones the <c>code_repo</c> on the first job of its repository, otherwise fetches it
    /// (§5 Clone), then checks that <c>origin/&lt;start_branch&gt;</c> exists. Writes nothing to the Project:
    /// <see cref="AfterCommitAsync"/> does.
    /// </summary>
    public async Task<JobCreationOutcome> PrepareAsync(JobRequest request, CancellationToken cancellationToken = default)
    {
        var ticket = request.Ticket;
        // code_repo must name a GitHub or Azure DevOps remote, otherwise needs-human "unknown host" (§9.2).
        if (ticket.CodeRepo is not { } codeRepo || RemoteRepository.Parse(codeRepo) is null)
        {
            logger.LogWarning("Ticket {ticket}: code_repo '{codeRepo}' is no GitHub or Azure DevOps remote",
                request.TicketUrl, Truncated(ticket.CodeRepo));
            return new JobCreationOutcome.NeedsHuman(request, RemoteRepository.UnknownHost);
        }

        // start_branch is validated before use (§9.2): a value git would take for an option never reaches it.
        if (ticket.StartBranch is not { } startBranch)
            return new JobCreationOutcome.NeedsHuman(request, "start_branch is missing from the ticket");
        if (GitRefName.Validate(startBranch) is { } invalid)
        {
            logger.LogWarning("Ticket {ticket}: start_branch '{startBranch}' refused", request.TicketUrl, Truncated(startBranch));
            return new JobCreationOutcome.NeedsHuman(request, $"start_branch: {invalid}");
        }

        var cloned = await git.CloneOrFetchAsync(codeRepo, cancellationToken).ConfigureAwait(false);
        if (cloned.Failure is { } failure)
        {
            var reason = $"cannot clone or fetch {codeRepo}: {failure.Message}";
            // A network failure that outlived its retries is the poll's, which the next one catches up (§7.1);
            // no access or an unknown repository does not come back by retrying: Needs human with the cause.
            return failure.Kind == CliFailureKind.Transient
                ? new JobCreationOutcome.Deferred(request, reason)
                : new JobCreationOutcome.NeedsHuman(request, reason);
        }

        bool exists;
        try
        {
            exists = await git.StartBranchExistsAsync(codeRepo, startBranch, cancellationToken).ConfigureAwait(false);
        }
        catch (GitCommandException e)
        {
            return new JobCreationOutcome.NeedsHuman(request, $"cannot read origin/{startBranch}: {e.Message}");
        }

        return exists
            ? new JobCreationOutcome.Prepared(new PreparedJob(request, codeRepo, startBranch))
            : new JobCreationOutcome.NeedsHuman(request, $"start_branch {startBranch} missing on origin");
    }

    /// <summary>
    /// Steps 3 and 4, in the transaction of <paramref name="db"/>, which the caller commits: takes the next job
    /// id, adds the worktree on <c>factory/&lt;job-id&gt;</c> at <c>origin/&lt;start_branch&gt;</c> without
    /// checkout, and inserts the job at stage <c>created</c> with its job event and its Status to write
    /// (In Progress): the three are committed together (§5 Integrity), with the job's <c>(scope)</c> work items
    /// (ticket 25).
    /// </summary>
    /// <remarks>
    /// No checkout happens here: on a large repository it would hold every other decision of the scheduler
    /// (§7.4, trap of §11). <see cref="AfterCommitAsync"/> fills the worktree.
    /// </remarks>
    /// <param name="startedBy">The user of a <c>jidota run</c> (ticket 29): the job event that creates the job is then that
    /// human action; <c>null</c> for a job the poller starts, created by jidota.</param>
    public async Task<JobCreationOutcome> CreateAsync(JidotaDbContext db, PreparedJob prepared, CancellationToken cancellationToken = default,
        string? startedBy = null)
    {
        var request = prepared.Request;
        var ticket = request.Ticket;
        var seq = await JidotaDatabase.NextJobSequenceAsync(db, cancellationToken).ConfigureAwait(false);
        var jobId = JobNaming.JobId(checked((int)seq), ticket.Id, ticket.Title);
        var worktree = git.WorktreePath(jobId);

        // A folder no job owns is never reused, nor written in (§7.2): a human removes it. Needs human rather
        // than a plain error, as in factory.py, because the poller would otherwise retry it at every poll.
        if (Directory.Exists(worktree) || File.Exists(worktree))
        {
            if (await db.Jobs.AnyAsync(j => j.Worktree == worktree, cancellationToken).ConfigureAwait(false))
                throw new InvalidOperationException($"Job id {jobId} is new, yet a job already owns the worktree {worktree}.");
            return new JobCreationOutcome.NeedsHuman(request, $"worktree {worktree} already exists");
        }

        // Always from origin/<start_branch>, just fetched, never from a local branch.
        var added = await git.AddWorktreeAsync(prepared.CodeRepo, prepared.StartBranch, jobId, cancellationToken).ConfigureAwait(false);
        if (added.Failure is { } failure)
            return new JobCreationOutcome.NeedsHuman(request, $"git worktree add failed: {failure.Message}");

        var now = _clock.GetUtcNow();
        var job = new Job
        {
            Id = jobId,
            TicketUrl = request.TicketUrl,
            TicketId = ticket.Id,
            Key = ticket.Key,
            Title = ticket.Title,
            SpecUrl = request.SpecUrl,
            SpecTitle = request.SpecTitle,
            CodeRepository = prepared.CodeRepo,
            StartBranch = prepared.StartBranch,
            Branch = JobNaming.Branch(jobId),
            Worktree = worktree,
            Touches = [.. ticket.Touches],
            Stage = JobStage.Created,
            PendingStatus = StatusMapping.TicketStatus(JobStage.Created),
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Jobs.Add(job);
        db.JobEvents.Add(new JobEvent
        {
            JobId = jobId,
            Time = now,
            Kind = startedBy is null ? JobEventKind.Transition : JobEventKind.HumanAction,
            FromStage = null,
            ToStage = JobStage.Created,
            Who = startedBy ?? JidotaDatabase.Jidota,
        });
        // The work items the job implements, from the spec's (scope) sources, committed with the job (ticket 25).
        // Only their reference and title, as the spec gives them: no work item is read (§1 non-goal).
        db.JobWorkItems.AddRange(JobResults.WorkItems(jobId, request.SpecTitle, request.SpecBody));
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
        return new JobCreationOutcome.Created(prepared, job);
    }

    /// <summary>
    /// Step 5, once <see cref="CreateAsync"/> is committed and outside the scheduler lock: writes the ticket's
    /// Status, fills the worktree (<c>git reset --hard -q</c>), writes <c>spec.md</c> in the job folder, then
    /// moves the job to <c>build</c>. For a ticket refused before its job, writes Needs human.
    /// </summary>
    /// <returns>The outcome given, the job as it ended for <see cref="JobCreationOutcome.Created"/>.</returns>
    public async Task<JobCreationOutcome> AfterCommitAsync(JobCreationOutcome outcome, CancellationToken cancellationToken = default)
    {
        switch (outcome)
        {
            case JobCreationOutcome.NeedsHuman refused:
                // §9.2: the ticket goes to Needs human with the reason; the reason is logged.
                logger.LogWarning("Ticket {ticket} not started, set to Needs human: {reason}", refused.Request.TicketUrl, refused.Reason);
                await status.TryWriteTicketAsync(refused.Request.TicketUrl, ProjectStatus.NeedsHuman, cancellationToken).ConfigureAwait(false);
                return outcome;

            case JobCreationOutcome.Deferred deferred:
                logger.LogWarning("Ticket {ticket} not started, stays Ready for the next poll: {reason}", deferred.Request.TicketUrl, deferred.Reason);
                return outcome;

            case JobCreationOutcome.Created created:
                return created with { Job = await StartAsync(created, cancellationToken).ConfigureAwait(false) };

            default:
                throw new ArgumentException($"{outcome.GetType().Name} is not an outcome of a committed creation.", nameof(outcome));
        }
    }

    /// <summary>
    /// A job found at <c>created</c> on start (ticket 30): step 5 again, from <paramref name="request"/>, read from the Project
    /// by the recovery. Each part is idempotent (§7.2): the Status already right is left alone, the worktree recorded for
    /// the job is filled again (nothing has run in it yet), and <c>spec.md</c> is written whole.
    /// </summary>
    /// <returns>The job as it ended: at build, or needs-human when its worktree cannot be filled.</returns>
    public Task<Job> ResumeAsync(Job job, JobRequest request, CancellationToken cancellationToken = default) =>
        StartAsync(new JobCreationOutcome.Created(new PreparedJob(request, job.CodeRepository, job.StartBranch), job), cancellationToken, resumed: true);

    private async Task<Job> StartAsync(JobCreationOutcome.Created created, CancellationToken cancellationToken, bool resumed = false)
    {
        var job = created.Job;
        var request = created.From.Request;
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = job.Id });
        logger.LogInformation(resumed ? "Job {job} resumed at created for {ticket}" : "Job {job} created for {ticket}", job.Id, job.TicketUrl);

        // The Status written after the commit (§5 Integrity); a failed write stays pending for the next poll.
        await status.TryWriteAsync(job.Id, cancellationToken: cancellationToken).ConfigureAwait(false);

        var filled = await git.FillWorktreeAsync(job.Id, cancellationToken).ConfigureAwait(false);
        if (filled.Failure is { } failure)
        {
            // The job and its branch exist: no agent runs; the human fixes the cause and cancels the job (§11).
            var reason = $"checkout of the worktree failed: {failure.Message}";
            await status.TransitionAsync(new JobTransition { JobId = job.Id, To = JobStage.NeedsHuman, Reason = reason },
                cancellationToken: cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Job {job} → needs-human: {reason}", job.Id, reason);
            return await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false);
        }

        var ticket = request.Ticket;
        // The key is the ticket's issue reference (#<n>, ticket 38); a ticket published without one is
        // still the issue of its URL.
        var key = JobNaming.TicketKey(ticket.Key, request.TicketUrl);
        JobFiles.WriteSpec(new JobSpec(
            job,
            JobFiles.JobFolder(paths, job.Id),
            ticket.BaseCommit,
            JobNaming.CommitSubject(ticket.Id, ticket.Title, key),
            request.Dependencies,
            JobFiles.TicketRaw(ticket.Id, ticket.Title, request.TicketBody),
            JobFiles.SpecRaw(request.SpecTitle, request.SpecBody)));

        await status.TransitionAsync(new JobTransition { JobId = job.Id, To = JobStage.Build }, cancellationToken: cancellationToken)
            .ConfigureAwait(false);
        logger.LogInformation("Job {job} → build", job.Id);
        return await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false);
    }

    private async Task<Job> ReadAsync(string jobId, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
    }

    private static string? Truncated(string? value) =>
        value is { Length: > LoggedValueLength } ? value[..LoggedValueLength] + "…" : value;
}
