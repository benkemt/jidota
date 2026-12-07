using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>What the recovery of one start did (ticket 30).</summary>
/// <param name="CrashedRuns">The runs found <c>running</c>, now <c>crashed</c>.</param>
/// <param name="Started">The jobs whose loop was started again, at build, review, rework or approve.</param>
/// <param name="Restored">Ticket Statuses put back to their job's.</param>
/// <param name="PendingWritten">Pending Statuses written.</param>
internal sealed record RecoveryResult(IReadOnlyList<long> CrashedRuns, IReadOnlyList<string> Started, int Restored, int PendingWritten);

/// <summary>
/// The recovery of every start of the instance (ARCHITECTURE.md §1: a job survives a stop, a crash or a reboot; §7.2, §7.3;
/// ticket 30), run by <see cref="InstanceService"/> once the instance lock is held, before the first poll:
/// <list type="number">
/// <item>runs still <c>running</c> in the database have no process: they end <c>crashed</c>;</item>
/// <item>each job not in done, cancelled, needs-human or blocked resumes at its stage: a crashed run is started again
/// once, a second failure sends the job to needs-human (<see cref="AgentStages"/>); a job between two runs starts its
/// next run;</item>
/// <item>the Status of every ticket with an open job is written again from its job (ticket 21).</item>
/// </list>
/// The operator only runs <c>jidota start</c>; a job left in needs-human is released with <c>approve</c> or <c>rework</c>
/// (ticket 29).
/// </summary>
/// <remarks>
/// <para>
/// A job resumes at its stage, whatever it is: build, review, rework and approve start its loop, which reads from
/// <c>agent_runs</c> what each step has already run; created does the end of the job creation again; pr delivers again
/// when the delivery did not happen. Every step is idempotent on re-run (§7.2): the worktree recorded for the job is
/// reused, an open PR is updated, never duplicated, and a Status already right is left alone.
/// </para>
/// <para>
/// The loops are started after step 3, not before: a loop's first transition writes its Status too, and a step 3 read
/// before it would put back the Status of the stage the job has just left.
/// </para>
/// </remarks>
internal sealed class Recovery(
    JidotaDatabase database,
    ISecretMasker masker,
    JobCreation creation,
    IPullRequestStage pullRequest,
    StatusWriter status,
    IGitHost git,
    IGitHubHost gitHub,
    GitHubProject project,
    IJobRunner runner,
    ILogger<Recovery> logger,
    TimeProvider? clock = null)
{
    /// <summary>The stages that do not resume: the job is over, or waits for a human (§7.3).</summary>
    private static readonly HashSet<JobStage> NotResumed = [JobStage.Done, JobStage.Cancelled, JobStage.NeedsHuman, JobStage.Blocked];

    /// <summary>The stages a job loop drives (<see cref="AgentStages"/>).</summary>
    private static readonly HashSet<JobStage> Loop = [JobStage.Build, JobStage.Review, JobStage.Rework, JobStage.Approve];

    public async Task<RecoveryResult> RunAsync(CancellationToken cancellationToken = default)
    {
        // 1. Before anything starts a run: every run still running belongs to an instance that is gone.
        var crashed = await new RunRecorder(database, masker, clock).CloseOrphanedRunsAsync(cancellationToken).ConfigureAwait(false);
        foreach (var run in crashed)
            logger.LogWarning("Run {run} of job {job} ({agent}, round {round}) had no process left: ended crashed", run.Id, run.JobId, run.Agent, run.Round);

        // 2. Every job that resumes, in the order of its id.
        List<Job> jobs;
        await using (var db = database.CreateContext())
            jobs = await db.Jobs.AsNoTracking().Where(j => !NotResumed.Contains(j.Stage)).OrderBy(j => j.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

        IReadOnlyList<ProjectItem>? items = null;
        if (jobs.Any(j => j.Stage == JobStage.Created))
            items = await ReadItemsAsync("jobs at created stay there until the next start", cancellationToken).ConfigureAwait(false);

        var toStart = new List<string>();
        foreach (var job in jobs)
        {
            using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = job.Id });
            var stage = job.Stage switch
            {
                JobStage.Created => await ResumeCreatedAsync(job, items, cancellationToken).ConfigureAwait(false),
                JobStage.Pr => await ResumePrAsync(job, cancellationToken).ConfigureAwait(false),
                _ => job.Stage,
            };
            if (Loop.Contains(stage))
                toStart.Add(job.Id);
        }

        // 3. The Statuses, from the jobs as they now are.
        var (restored, pending) = await RewriteStatusesAsync(cancellationToken).ConfigureAwait(false);

        // 2, its runs: each loop in the background; the instance goes on starting meanwhile.
        var started = toStart.Where(runner.Start).ToList();
        foreach (var jobId in started)
            logger.LogInformation("Job {job} resumed at its stage", jobId);

        logger.LogInformation("Recovery done: {crashed} run(s) crashed, {started} job(s) resumed, {restored} Status(es) put back, {pending} pending written",
            crashed.Count, started.Count, restored, pending);
        return new RecoveryResult([.. crashed.Select(r => r.Id)], started, restored, pending);
    }

    /// <summary>
    /// created: the end of the job creation again (ticket 22: Status, worktree filled, <c>spec.md</c>, then build), from
    /// the ticket and its spec as the Project now has them, the only copy of them besides a <c>spec.md</c> that may be
    /// partly written. A ticket that can no longer give its request sends the job to needs-human with the reason the
    /// scheduler gives for it; a Project that cannot be read leaves the job at created for the next start.
    /// </summary>
    /// <returns>The stage the job is at now.</returns>
    private async Task<JobStage> ResumeCreatedAsync(Job job, IReadOnlyList<ProjectItem>? items, CancellationToken cancellationToken)
    {
        if (items is null)
            return job.Stage;

        string? refused;
        JobRequest? request = null;
        if (items.FirstOrDefault(i => i.Content.Url == job.TicketUrl) is not { } item)
            refused = $"the ticket {job.TicketUrl} of job {job.Id} is not in the Project {project}";
        else if (IssueParser.ParseProjectItem(item.Content.Title, item.Content.Body) is not ParsedIssue.Ticket { Value: var ticket })
            refused = IssueParser.InvalidTicketYaml;
        else
            (request, refused, _) = SchedulerRules.Request(item, ticket, items);

        if (refused is not null)
        {
            await status.TransitionAsync(new JobTransition
            {
                JobId = job.Id, To = JobStage.NeedsHuman, Reason = refused, ExpectedStage = JobStage.Created,
            }, cancellationToken: cancellationToken).ConfigureAwait(false);
            logger.LogWarning("Job {job} → needs-human: cannot resume at created: {reason}", job.Id, refused);
            return JobStage.NeedsHuman;
        }

        return (await creation.ResumeAsync(job, request!, cancellationToken).ConfigureAwait(false)).Stage;
    }

    /// <summary>
    /// pr: the job waits for its PR, which the poller follows (ticket 27). Delivered again (ticket 24) only when jidota
    /// stopped between the transition to pr and the end of its delivery: no open PR stored for the job, or a branch head
    /// that is not among the commits of the last delivery (a rework committed since). Never otherwise: on a PR merged or
    /// closed since its delivery, a new delivery would open a second PR. A job at pr with a reason was escalated by the
    /// approver: once delivered, it goes to needs-human with that reason, as the approve stage does (ticket 23).
    /// </summary>
    /// <returns>The stage the job is at now.</returns>
    private async Task<JobStage> ResumePrAsync(Job job, CancellationToken cancellationToken)
    {
        // The approve stage sets a reason at pr only for an escalation; approve, a human action, clears it (ticket 29).
        var escalated = job.Reason is not null;
        if (!await DeliveredAsync(job, cancellationToken).ConfigureAwait(false))
        {
            logger.LogInformation("Job {job}: delivery not done before the stop, delivered again", job.Id);
            await pullRequest.DeliverAsync(job.Id, escalated, cancellationToken).ConfigureAwait(false);
        }

        var now = await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false);
        if (escalated && now.Stage == JobStage.Pr)
        {
            try
            {
                await status.TransitionAsync(new JobTransition
                {
                    JobId = job.Id, To = JobStage.NeedsHuman, Reason = job.Reason, ExpectedStage = JobStage.Pr,
                }, cancellationToken: cancellationToken).ConfigureAwait(false);
                logger.LogInformation("Job {job} → needs-human: {reason}", job.Id, job.Reason);
            }
            catch (StageChangedException e)
            {
                logger.LogInformation("Job {job}: {message}", job.Id, e.Message);
            }
            now = await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false);
        }
        return now.Stage;
    }

    /// <summary>Whether the last delivery of a job at pr is done: an open PR stored, and the branch head among its commits.</summary>
    private async Task<bool> DeliveredAsync(Job job, CancellationToken cancellationToken)
    {
        bool open;
        await using (var db = database.CreateContext())
            open = await db.PullRequests.AnyAsync(p => p.JobId == job.Id && p.State == PullRequestState.Open, cancellationToken)
                .ConfigureAwait(false);
        if (!open)
            return false;

        string head;
        try
        {
            head = (await git.StartingCommitAsync(job.Id, cancellationToken).ConfigureAwait(false)).Head;
        }
        catch (Exception e) when (e is GitCommandException or ProcessStartException)
        {
            // The PR exists: a delivery that cannot be compared is not redone, as a redone one could open a second PR.
            logger.LogWarning("Job {job}: head of the worktree not read, its PR is kept as delivered: {message}", job.Id, e.Message);
            return true;
        }
        return job.Commits.Any(c => c.Sha == head);
    }

    /// <summary>Step 3: <see cref="StatusWriter.RestoreAsync"/> then the pending Statuses, as a poll does (ticket 27).</summary>
    private async Task<(int Restored, int Pending)> RewriteStatusesAsync(CancellationToken cancellationToken)
    {
        if (await ReadItemsAsync("Statuses are written again at the next poll", cancellationToken).ConfigureAwait(false) is not { } items)
            return (0, 0);
        List<ProjectItem> current = [.. items];
        try
        {
            var restored = await status.RestoreAsync(current, cancellationToken).ConfigureAwait(false);
            var pending = await status.WritePendingAsync(current, cancellationToken).ConfigureAwait(false);
            return (restored, pending);
        }
        catch (CliFailureException e)
        {
            logger.LogWarning("Statuses not written again at start, done at the next poll: {message}", e.Message);
            return (0, 0);
        }
    }

    private async Task<IReadOnlyList<ProjectItem>?> ReadItemsAsync(string otherwise, CancellationToken cancellationToken)
    {
        try
        {
            return await gitHub.ItemsAsync(project, cancellationToken).ConfigureAwait(false);
        }
        catch (CliFailureException e)
        {
            logger.LogError("The Project {project} cannot be read at start: {otherwise}: {message}", project, otherwise, e.Message);
            return null;
        }
    }

    private async Task<Job> ReadAsync(string jobId, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
    }
}
