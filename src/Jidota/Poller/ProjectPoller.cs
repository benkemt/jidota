using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jidota.Poller;

/// <summary>What one poll did (ticket 27): the end-of-poll log line, and the last poll of <c>jidota status</c> (§10).</summary>
/// <param name="Skipped">The Project could not be read after the retries: nothing else was done.</param>
/// <param name="TicketsSeen">The tickets of the Project (issues that are no spec), whatever their Status.</param>
/// <param name="JobsStarted">The jobs the scheduler created.</param>
/// <param name="Merged">Jobs at <c>pr</c> whose PR was merged: now done.</param>
/// <param name="Closed">Jobs at <c>pr</c> whose PR was closed without merge: now needs-human.</param>
/// <param name="Restored">Ticket Statuses put back.</param>
/// <param name="PendingWritten">Pending Statuses written.</param>
internal sealed record PollResult(
    DateTimeOffset At,
    bool Skipped,
    int TicketsSeen = 0,
    int JobsStarted = 0,
    int Merged = 0,
    int Closed = 0,
    int Restored = 0,
    int PendingWritten = 0);

/// <summary>
/// One poll of the GitHub Project (ARCHITECTURE.md §4 <c>Poller/</c>, §7.1, §11; ticket 27), in the order of the ticket:
/// <list type="number">
/// <item>read the Project items with their Status and issue bodies;</item>
/// <item>give them to the scheduler (ticket 26);</item>
/// <item>read the PR of each job at <c>pr</c>: merged → done, closed → needs-human;</item>
/// <item>put back the Status of a ticket with an open job that differs from its job's;</item>
/// <item>write the Statuses left pending (ticket 21).</item>
/// </list>
/// The scheduler runs before the PRs are read: a ticket whose dependency is merged during this poll is eligible from the
/// next one (§11 Runtime, PR merged).
/// </summary>
/// <remarks>
/// Not a conflict detector: a PR in conflict with its start branch is not detected (§1 non-goal); a human asks for a
/// rework.
/// </remarks>
internal sealed class ProjectPoller(
    IGitHubHost gitHub,
    IAzureDevOpsHost azureDevOps,
    GitHubProject project,
    Scheduler scheduler,
    StatusWriter status,
    JidotaDatabase database,
    ILogger<ProjectPoller> logger,
    TimeProvider? clock = null)
{
    /// <summary>The reason of a job whose PR is closed without being merged (§11 Runtime).</summary>
    public const string PrClosedWithoutMerge = "PR closed without merge";

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<PollResult> PollAsync(CancellationToken cancellationToken = default)
    {
        var at = _clock.GetUtcNow();

        // 1. A Project that cannot be read after the retries skips the whole poll: nothing is changed, the next poll
        // catches up (§7.1).
        IReadOnlyList<ProjectItem> items;
        try
        {
            items = await gitHub.ItemsAsync(project, cancellationToken).ConfigureAwait(false);
        }
        catch (CliFailureException e)
        {
            logger.LogError("Poll skipped: the Project {project} cannot be read: {message}", project, e.Message);
            return new PollResult(at, Skipped: true);
        }

        // 2. Eligible tickets started, in the order of the Project items.
        var decisions = await scheduler.ScheduleAsync(items, cancellationToken).ConfigureAwait(false);
        var started = decisions.Count(d => d is SchedulerDecision.Started);

        // 3. The PRs of the jobs at pr.
        var (merged, closed) = await FollowPullRequestsAsync(cancellationToken).ConfigureAwait(false);

        // 4 and 5 work on the Project as it is now: the Statuses written by steps 2 and 3 are not read as changes by hand.
        int restored = 0, pending = 0;
        try
        {
            List<ProjectItem> current = [.. await gitHub.ItemsAsync(project, cancellationToken).ConfigureAwait(false)];
            restored = await status.RestoreAsync(current, cancellationToken).ConfigureAwait(false);
            pending = await status.WritePendingAsync(current, cancellationToken).ConfigureAwait(false);
        }
        catch (CliFailureException e)
        {
            logger.LogWarning("Statuses not put back nor written in this poll, done at the next one: {message}", e.Message);
        }

        var seen = items.Count(i => i.Content is { Type: "Issue", Url: not null }
                                    && IssueParser.ParseProjectItem(i.Content.Title, i.Content.Body) is not ParsedIssue.Spec);
        logger.LogInformation("Poll done: {tickets} tickets seen, {started} jobs started", seen, started);
        return new PollResult(at, Skipped: false, seen, started, merged, closed, restored, pending);
    }

    private async Task<(int Merged, int Closed)> FollowPullRequestsAsync(CancellationToken cancellationToken)
    {
        List<(Job Job, PullRequestRecord? PullRequest)> atPr;
        await using (var db = database.CreateContext())
        {
            var jobs = await db.Jobs.AsNoTracking().Where(j => j.Stage == JobStage.Pr).OrderBy(j => j.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            var ids = jobs.Select(j => j.Id).ToList();
            var pullRequests = await db.PullRequests.AsNoTracking().Where(p => ids.Contains(p.JobId))
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            // The job's PR is its open one; the last stored when none is open.
            atPr = [.. jobs.Select(j => (j, pullRequests.Where(p => p.JobId == j.Id)
                .OrderBy(p => p.State == PullRequestState.Open).ThenBy(p => p.Id).LastOrDefault()))];
        }

        int merged = 0, closed = 0;
        foreach (var (job, pullRequest) in atPr)
        {
            using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = job.Id });
            if (pullRequest is null)
            {
                logger.LogWarning("Job {job} is at pr with no PR stored: its PR state is not read", job.Id);
                continue;
            }

            PullRequestStatus state;
            try
            {
                state = await JobResults.ReadPullRequestAsync(pullRequest, job.CodeRepository, gitHub, azureDevOps, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (CliFailureException e)
            {
                logger.LogWarning("PR {url} of job {job} not read, read again at the next poll: {message}", pullRequest.Url, job.Id, e.Message);
                continue;
            }

            var transition = state.State switch
            {
                // Done only once the PR is merged (Invariant 1): the merge commit is stored with the transition, which the
                // Status Done requires (ticket 21); the spec goes Done with its last ticket.
                PullRequestState.Merged => new JobTransition { JobId = job.Id, To = JobStage.Done, ExpectedStage = JobStage.Pr },
                PullRequestState.Closed => new JobTransition
                {
                    JobId = job.Id, To = JobStage.NeedsHuman, Reason = PrClosedWithoutMerge, ExpectedStage = JobStage.Pr,
                },
                _ => null,
            };
            if (transition is null)
                continue;

            try
            {
                await status.TransitionAsync(transition,
                    (db, ct) => JobResults.StorePullRequestAsync(db, pullRequest.Url, state, ct), cancellationToken).ConfigureAwait(false);
            }
            catch (StageChangedException e)
            {
                // A human action moved the job while its PR was read: it is no longer the poller's to move.
                logger.LogInformation("Job {job}: PR {url} is {state}, but {message}", job.Id, pullRequest.Url, state.State, e.Message);
                continue;
            }

            logger.LogInformation("Job {job} → {stage}: PR {url} {state}", job.Id, transition.To, pullRequest.Url, state.State);
            if (state.State == PullRequestState.Merged)
                merged++;
            else
                closed++;
        }
        return (merged, closed);
    }
}

/// <summary>
/// The poller as a hosted service (§2.2): a poll at start, then one every poll interval (<c>config.json</c>, 5 min, §8.3),
/// so a Ready ticket starts within one interval when a slot is free (§8.1). A poll that fails is logged and skipped; the
/// next one catches up (§7.1).
/// </summary>
internal sealed class PollerService(ProjectPoller poller, JidotaConfig config, ILogger<PollerService> logger, TimeProvider? clock = null)
    : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    /// <summary>The last poll, for <c>jidota status</c> (§10); <c>null</c> before the first.</summary>
    public PollResult? LastPoll { get; private set; }

    /// <summary>Polls done since the start, skipped ones included.</summary>
    public int Polls { get; private set; }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The timer starts with the first poll: the next one is one interval after the start, however long a poll takes.
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(config.PollIntervalMinutes), _clock);
        try
        {
            do
            {
                await PollOnceAsync(stoppingToken).ConfigureAwait(false);
            }
            while (await timer.WaitForNextTickAsync(stoppingToken).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Stopping.
        }
    }

    private async Task PollOnceAsync(CancellationToken stoppingToken)
    {
        try
        {
            LastPoll = await poller.PollAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Anything else a poll meets (the database unreachable…) skips it too, rather than stopping the poller.
            logger.LogError(e, "Poll failed, skipped: the next one catches up");
            LastPoll = new PollResult(_clock.GetUtcNow(), Skipped: true);
        }
        Polls++;
    }
}
