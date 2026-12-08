using System.Collections.Concurrent;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>
/// How a human action ended, with the HTTP status and the exit code of ARCHITECTURE.md §6 Errors (ticket 29): ticket 31
/// sends the first, ticket 32 exits with the second.
/// </summary>
internal enum ActionStatus
{
    /// <summary>Done: 200, exit 0.</summary>
    Done,

    /// <summary>Accepted, the job runs in the background: 202, exit 0.</summary>
    Accepted,

    /// <summary>A <c>[HUMAN]</c> ticket: 422, exit 2.</summary>
    HumanTicket,

    /// <summary>The ticket has an open job, the job is not at a stage that allows the action, or a run is active: 409, exit 3.</summary>
    Conflict,

    /// <summary>Not eligible: Status not Ready, or a dependency not Done (the list is returned): 422, exit 4.</summary>
    NotEligible,

    /// <summary>Busy: touches overlap an open job of the repository, or no free slot: 409, exit 5.</summary>
    Busy,

    /// <summary>Unknown job or issue: 404, exit 1.</summary>
    NotFound,

    /// <summary>Any other error (message on stderr): exit 1.</summary>
    Failed,
}

/// <summary>The outcome of a human action: its status, a message for the person, and what it touched.</summary>
internal sealed record ActionResult(ActionStatus Status, string Message)
{
    /// <summary>The job acted on, as it is after the action; for <c>run</c>, the job started.</summary>
    public Job? Job { get; init; }

    /// <summary>For <c>run</c> of a spec: the decision for each of its tickets, in the order of the Project.</summary>
    public IReadOnlyList<SchedulerDecision> Decisions { get; init; } = [];

    /// <summary>For <c>run</c> refused with <see cref="ActionStatus.NotEligible"/>: every dependency and its Status.</summary>
    public IReadOnlyList<DependencyStatus> Dependencies { get; init; } = [];

    /// <summary>For <c>cancel</c>: what was not undone and why (a worktree with uncommitted changes, a PR not closed).</summary>
    public IReadOnlyList<string> Kept { get; init; } = [];

    /// <summary>The exit code of the CLI (§6): 0 to 5 keep the meaning they have in <c>factory.py</c>.</summary>
    public int ExitCode => Status switch
    {
        ActionStatus.Done or ActionStatus.Accepted => 0,
        ActionStatus.HumanTicket => 2,
        ActionStatus.Conflict => 3,
        ActionStatus.NotEligible => 4,
        ActionStatus.Busy => 5,
        _ => 1,
    };

    /// <summary>
    /// The HTTP status of the local API (§6); <c>null</c> for <see cref="ActionStatus.Failed"/>, which §6 does not give: the
    /// local API answers it 500 (<see cref="Web.LocalApi"/>, ticket 31).
    /// </summary>
    public int? HttpStatus => Status switch
    {
        ActionStatus.Done => 200,
        ActionStatus.Accepted => 202,
        ActionStatus.HumanTicket or ActionStatus.NotEligible => 422,
        ActionStatus.Conflict or ActionStatus.Busy => 409,
        ActionStatus.NotFound => 404,
        _ => null,
    };
}

/// <summary>
/// The four human actions as the local API calls them (ticket 31): <see cref="HumanActions"/> in the instance, a fake in the
/// tests of the routes.
/// </summary>
internal interface IHumanActions
{
    /// <inheritdoc cref="HumanActions.RunAsync"/>
    Task<ActionResult> RunAsync(string target, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="HumanActions.ApproveAsync"/>
    Task<ActionResult> ApproveAsync(string jobId, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="HumanActions.ReworkAsync"/>
    Task<ActionResult> ReworkAsync(string jobId, string note, CancellationToken cancellationToken = default);

    /// <inheritdoc cref="HumanActions.CancelAsync"/>
    Task<ActionResult> CancelAsync(string jobId, CancellationToken cancellationToken = default);
}

/// <summary>
/// The four actions a human takes on jobs (ARCHITECTURE.md §4, §5 Job event, §6, §11; ticket 29): <c>run</c>,
/// <c>approve</c>, <c>rework</c>, <c>cancel</c>. Implemented once here: the CLI and the dashboard both reach them through
/// the local API (ticket 31), so a human action has one code path whichever way it comes.
/// </summary>
/// <remarks>
/// <para>
/// Every action that moves a job writes one <c>job_events</c> row of kind <c>human-action</c>: who (the OS user name),
/// when, the note. Which action it was is the stage it moved the job to, as <c>job_events</c> has no other column
/// (ticket 11): <c>created</c> for run, <c>pr</c> for approve, <c>rework</c> for rework, <c>cancelled</c> for cancel.
/// </para>
/// <para>
/// The actions on one job are serialized, and each transition is applied only from the stage it was decided from
/// (<see cref="JobTransition.ExpectedStage"/>): a poll that moves the job meanwhile makes the action refused, not doubled.
/// </para>
/// </remarks>
internal sealed class HumanActions(
    Scheduler scheduler,
    IJobRunner runner,
    IPullRequestStage pullRequest,
    StatusWriter status,
    IGitHost git,
    IGitHubHost gitHub,
    IAzureDevOpsHost azureDevOps,
    GitHubProject project,
    JidotaDatabase database,
    JidotaConfig config,
    JidotaPaths paths,
    ILogger<HumanActions> logger,
    string? user = null) : IHumanActions
{
    /// <summary>Who acts: the OS user name (ticket 29). The instance runs as its owner, the only caller (§9.1).</summary>
    private readonly string _who = user ?? Environment.UserName;

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _jobLocks = new(StringComparer.Ordinal);

    /// <summary>The stages <c>rework</c> is allowed from.</summary>
    private static readonly HashSet<JobStage> Reworkable = [JobStage.NeedsHuman, JobStage.Blocked, JobStage.Pr];

    // --- run --------------------------------------------------------------------------------------

    /// <summary>
    /// <c>jidota run &lt;ticket | spec&gt;</c>: starts now what the poller would start, by the scheduler's rules (ticket 26):
    /// Ready, open, not <c>[HUMAN]</c>, dependencies Done, touches and slots. For a spec, each of its tickets that meets
    /// them; the others are listed with the reason.
    /// </summary>
    /// <param name="target">The issue URL of the ticket or the spec, as in the Project.</param>
    public async Task<ActionResult> RunAsync(string target, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<ProjectItem> items;
        try
        {
            items = await gitHub.ItemsAsync(project, cancellationToken).ConfigureAwait(false);
        }
        catch (CliFailureException e)
        {
            return new ActionResult(ActionStatus.Failed, $"the Project {project} cannot be read: {e.Message}");
        }

        if (items.FirstOrDefault(i => i.Content.Url == target) is not { } item)
            return new ActionResult(ActionStatus.NotFound, $"{target} is not an issue of the Project {project}");
        if (item.Content.Type != "Issue")
            return new ActionResult(ActionStatus.NotFound, $"{target} is not an issue");

        if (IssueParser.ParseProjectItem(item.Content.Title, item.Content.Body) is ParsedIssue.Spec)
            return await RunSpecAsync(target, items, cancellationToken).ConfigureAwait(false);

        var decision = await scheduler.StartAsync(item, items, cancellationToken, startedBy: _who).ConfigureAwait(false);
        var result = Of(decision);
        logger.LogInformation("Human action run {ticket} by {who}: {status}, {message}", target, _who, result.Status, result.Message);
        return result;
    }

    /// <summary>
    /// A spec: each of its tickets (the Project items whose yaml names it as <c>parent_spec</c>), in the order of the Project,
    /// through the scheduler. Accepted whatever each ticket's decision, as <c>factory.py</c> exits 0 for a spec and lists
    /// what it skipped (§6: exit codes 0 to 5 keep their meaning).
    /// </summary>
    private async Task<ActionResult> RunSpecAsync(string specUrl, IReadOnlyList<ProjectItem> items, CancellationToken cancellationToken)
    {
        var tickets = items.Where(i => i.Content is { Type: "Issue", Url: not null }
                                       && IssueParser.ParseProjectItem(i.Content.Title, i.Content.Body) is ParsedIssue.Ticket { Value.ParentSpec: var parent }
                                       && parent == specUrl)
            .ToList();
        var decisions = new List<SchedulerDecision>();
        foreach (var ticket in tickets)
            decisions.Add(await scheduler.StartAsync(ticket, items, cancellationToken, startedBy: _who).ConfigureAwait(false));

        var started = decisions.OfType<SchedulerDecision.Started>().ToList();
        var message = $"spec {specUrl}: {started.Count} of {decisions.Count} tickets started" +
                      string.Concat(decisions.Where(d => d is not SchedulerDecision.Started).Select(d => $"; {d.Ticket}: {Of(d).Message}"));
        logger.LogInformation("Human action run {spec} by {who}: {message}", specUrl, _who, message);
        return new ActionResult(ActionStatus.Accepted, message) { Decisions = decisions };
    }

    /// <summary>A scheduler decision for one ticket, as the result of <c>run</c> (§6 Errors).</summary>
    private static ActionResult Of(SchedulerDecision decision) => decision switch
    {
        SchedulerDecision.Started started => new ActionResult(ActionStatus.Accepted, $"job {started.Job.Id} started") { Job = started.Job },
        SchedulerDecision.Human => new ActionResult(ActionStatus.HumanTicket, "a [HUMAN] ticket: a person does it, jidota never starts one"),
        SchedulerDecision.HasOpenJob open => new ActionResult(ActionStatus.Conflict,
            open.JobId is null ? "the ticket's job is being created" : $"the ticket already has an open job, {open.JobId}"),
        SchedulerDecision.NotReady notReady => new ActionResult(ActionStatus.NotEligible,
            $"the Status is {notReady.Status ?? "empty"}, not {ProjectStatus.Ready}"),
        SchedulerDecision.Waiting waiting => new ActionResult(ActionStatus.NotEligible,
            "dependencies not Done: " + string.Join(", ", waiting.NotDone.Select(d => $"{d.DependsOn} ({d.Ticket}) is {d.Status ?? "without Status"}")))
        {
            Dependencies = waiting.Dependencies,
        },
        SchedulerDecision.Busy busy => new ActionResult(ActionStatus.Busy, busy.Reason),
        SchedulerDecision.NeedsHuman needsHuman => new ActionResult(ActionStatus.Failed, $"not started, set to Needs human: {needsHuman.Reason}"),
        SchedulerDecision.Deferred deferred => new ActionResult(ActionStatus.Failed, $"not started, still Ready: {deferred.Reason}"),
        SchedulerDecision.Closed => new ActionResult(ActionStatus.Failed, "the issue is closed"),
        SchedulerDecision.SpecIssue => new ActionResult(ActionStatus.Failed, "a spec issue is never started itself"),
        SchedulerDecision.NotAnIssue => new ActionResult(ActionStatus.NotFound, "not an issue"),
        SchedulerDecision.Stopping => new ActionResult(ActionStatus.Failed, "not started: jidota is stopping, no new job starts"),
        _ => new ActionResult(ActionStatus.Failed, decision.GetType().Name),
    };

    // --- approve ----------------------------------------------------------------------------------

    /// <summary>
    /// <c>jidota approve &lt;job&gt;</c>: a needs-human job → stage <c>pr</c>, its draft PR opened or updated (ticket 24),
    /// without the escalation reasons on top: a human has accepted it as it is (code-factory skill, step 6). A delivery that
    /// fails sends the job back to needs-human with the reason, which is returned.
    /// </summary>
    public Task<ActionResult> ApproveAsync(string jobId, CancellationToken cancellationToken = default) =>
        OnJobAsync(jobId, "approve", async job =>
        {
            if (job.Stage != JobStage.NeedsHuman)
                return Refused(job, $"job {job.Id} is at {Word(job.Stage)}: approve needs a needs-human job");
            if (await RunActiveAsync(job.Id, cancellationToken).ConfigureAwait(false))
                return RunActive(job);

            if (await HumanTransitionAsync(job, JobStage.Pr, note: null, round: null, also: null, cancellationToken).ConfigureAwait(false) is { } moved)
                return moved;
            await pullRequest.DeliverAsync(job.Id, escalated: false, cancellationToken).ConfigureAwait(false);

            var after = await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false);
            return after!.Stage == JobStage.Pr
                ? new ActionResult(ActionStatus.Done, $"job {job.Id} approved: draft PR opened or updated") { Job = after }
                : new ActionResult(ActionStatus.Failed, $"job {job.Id} approved, but back to needs-human: {after.Reason}") { Job = after };
        }, cancellationToken);

    // --- rework -----------------------------------------------------------------------------------

    /// <summary>
    /// <c>jidota rework &lt;job&gt; &lt;note&gt;</c> (code-factory skill, step 7): a needs-human, blocked or pr job goes back to
    /// the builder. <c>round-&lt;n&gt;/review-human.md</c> (n = round + 1) holds the note verbatim and is the only file of
    /// that round, stored as a human round: the rework count starts again (ticket 20). The builder resumes on it (a BLOCKED
    /// builder restarts at pass 0 with the note as its answer), then a full review round n + 1 runs. The job runs even when
    /// the slots are full: a human asked for it. Its ticket goes back to In Progress; the next delivery updates the same PR.
    /// </summary>
    public Task<ActionResult> ReworkAsync(string jobId, string note, CancellationToken cancellationToken = default) =>
        OnJobAsync(jobId, "rework", async job =>
        {
            if (string.IsNullOrWhiteSpace(note))
                return new ActionResult(ActionStatus.Failed, "a rework needs a note: what the builder must change") { Job = job };
            if (!Reworkable.Contains(job.Stage))
                return Refused(job, $"job {job.Id} is at {Word(job.Stage)}: rework needs a needs-human, blocked or pr job");
            if (await RunActiveAsync(job.Id, cancellationToken).ConfigureAwait(false))
                return RunActive(job);

            var round = job.Round + 1;
            var jobFolder = JobFiles.JobFolder(paths, job.Id);
            string? written = null;
            // The file is written in the transaction, after the stage is checked under the row lock: a refused transition
            // leaves no review-human.md behind, which would turn a later review round into a human one.
            async Task WriteRoundAsync(JidotaDbContext db, CancellationToken ct)
            {
                written = JobFiles.WriteHumanReview(jobFolder, round, note);
                var outcome = RoundRules.Decide(RoundRules.Read(jobFolder, round, config.Reviewers), config.MaxReworkRounds, [], new HashSet<string>());
                await RoundRules.StoreAsync(db, job.Id, outcome, ct).ConfigureAwait(false);
            }

            ActionResult? moved;
            try
            {
                moved = await HumanTransitionAsync(job, JobStage.Rework, note, round, WriteRoundAsync, cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                if (written is not null)
                    File.Delete(written);
                throw;
            }
            if (moved is not null)
            {
                if (written is not null)
                    File.Delete(written);
                return moved;
            }

            // During a drain stop no run starts (ticket 30): the rework is committed, and the next start resumes it.
            var started = runner.Start(job.Id);
            return new ActionResult(ActionStatus.Accepted, started
                ? $"job {job.Id}: rework round {round} started"
                : $"job {job.Id}: rework round {round} recorded; jidota is stopping, it starts at the next start")
            {
                Job = await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false),
            };
        }, cancellationToken);

    // --- cancel -----------------------------------------------------------------------------------

    /// <summary>
    /// <c>jidota cancel &lt;job&gt;</c> (§4 cancelled, §11 cancel during a run): the run in progress is killed with its process
    /// tree (run <c>cancelled</c>), the job is cancelled (ticket → Todo), its open draft PR closed, its worktree removed —
    /// never one with uncommitted changes, which is kept and the reason returned — and its branch kept. The job is
    /// cancelled first: a PR that cannot be closed or a worktree kept is returned in <see cref="ActionResult.Kept"/>, for
    /// the human to finish by hand, rather than leaving the job open.
    /// </summary>
    public Task<ActionResult> CancelAsync(string jobId, CancellationToken cancellationToken = default) =>
        OnJobAsync(jobId, "cancel", async job =>
        {
            if (SchedulerRules.Closed.Contains(job.Stage))
                return Refused(job, $"job {job.Id} is {Word(job.Stage)}: there is nothing to cancel");

            // Kills the process tree of the run in progress (the launcher, ticket 18) and waits for the loop to end, so no
            // transition of the loop lands after the cancel.
            if (await runner.StopAsync(job.Id).ConfigureAwait(false))
                logger.LogInformation("Job {job}: run stopped for the cancel", job.Id);
            job = (await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false))!;
            if (SchedulerRules.Closed.Contains(job.Stage))
                return Refused(job, $"job {job.Id} is {Word(job.Stage)}: there is nothing to cancel");

            if (await HumanTransitionAsync(job, JobStage.Cancelled, note: null, round: null, also: null, cancellationToken).ConfigureAwait(false) is { } moved)
                return moved;

            var kept = new List<string>();
            await ClosePullRequestsAsync(job, kept, cancellationToken).ConfigureAwait(false);

            // Never with --force (Invariant 10): git keeps a worktree with changes, and says why. The branch is kept.
            var removal = await git.RemoveWorktreeAsync(job.CodeRepository, job.Id, cancellationToken).ConfigureAwait(false);
            if (!removal.Removed)
            {
                kept.Add($"worktree {job.Worktree} kept: {removal.Reason}");
                logger.LogWarning("Job {job}: worktree {worktree} kept: {reason}", job.Id, job.Worktree, removal.Reason);
            }

            var message = $"job {job.Id} cancelled, branch {job.Branch} kept" + string.Concat(kept.Select(k => "; " + k));
            return new ActionResult(ActionStatus.Done, message)
            {
                Job = await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false),
                Kept = kept,
            };
        }, cancellationToken);

    /// <summary>Closes the open PRs of the job, as stored (ticket 24), and stores them closed.</summary>
    private async Task ClosePullRequestsAsync(Job job, List<string> kept, CancellationToken cancellationToken)
    {
        List<PullRequestRecord> open;
        await using (var db = database.CreateContext())
            open = await db.PullRequests.AsNoTracking().Where(p => p.JobId == job.Id && p.State == PullRequestState.Open)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

        var repository = RemoteRepository.Parse(job.CodeRepository);
        foreach (var pr in open)
        {
            try
            {
                if (repository is null)
                    throw new CliFailureException(new CliFailure(CliFailureKind.Failed, RemoteRepository.UnknownHost));
                if (pr.Host == PullRequestHost.GitHub)
                    await gitHub.ClosePullRequestAsync($"{repository.Owner}/{repository.Name}", pr.Number, cancellationToken).ConfigureAwait(false);
                else
                    await azureDevOps.ClosePullRequestAsync(repository, pr.Number, cancellationToken).ConfigureAwait(false);
            }
            catch (CliFailureException e)
            {
                kept.Add($"PR {pr.Url} not closed: {e.Message}");
                logger.LogError("Job {job}: PR {url} not closed: {message}", job.Id, pr.Url, e.Message);
                continue;
            }

            await using var db = database.CreateContext();
            await db.PullRequests.Where(p => p.Id == pr.Id)
                .ExecuteUpdateAsync(s => s.SetProperty(p => p.State, PullRequestState.Closed), cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Job {job}: PR {url} closed", job.Id, pr.Url);
        }
    }

    // --- shared -----------------------------------------------------------------------------------

    /// <summary>Runs <paramref name="action"/> on the job, one action at a time per job; an unknown job is 404.</summary>
    private async Task<ActionResult> OnJobAsync(string jobId, string name, Func<Job, Task<ActionResult>> action, CancellationToken cancellationToken)
    {
        var gate = _jobLocks.GetOrAdd(jobId, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = jobId });
            if (await ReadAsync(jobId, cancellationToken).ConfigureAwait(false) is not { } job)
                return new ActionResult(ActionStatus.NotFound, $"no job {jobId}");
            var result = await action(job).ConfigureAwait(false);
            logger.LogInformation("Human action {action} on job {job} by {who}: {status}, {message}", name, jobId, _who, result.Status, result.Message);
            return result;
        }
        finally
        {
            gate.Release();
        }
    }

    /// <summary>
    /// The transition of a human action, from the stage the job was read at: committed with its job event (who, note) and
    /// its Status, then the Status written (ticket 21). <c>null</c> once done; the refusal when the job has moved meanwhile.
    /// </summary>
    private async Task<ActionResult?> HumanTransitionAsync(Job job, JobStage to, string? note, int? round,
        Func<JidotaDbContext, CancellationToken, Task>? also, CancellationToken cancellationToken)
    {
        try
        {
            await status.TransitionAsync(new JobTransition
            {
                JobId = job.Id,
                To = to,
                Round = round,
                Kind = JobEventKind.HumanAction,
                Who = _who,
                Note = note,
                ExpectedStage = job.Stage,
            }, also, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Job {job} → {stage} by {who}", job.Id, to, _who);
            return null;
        }
        catch (StageChangedException e)
        {
            return new ActionResult(ActionStatus.Conflict, e.Message) { Job = await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false) };
        }
    }

    /// <summary>
    /// Whether a run of the job is active: its loop is running here, or an agent run of it is still <c>running</c> in the
    /// database (§11: <c>rework</c> or <c>approve</c> while a run of the job is active is refused).
    /// </summary>
    private async Task<bool> RunActiveAsync(string jobId, CancellationToken cancellationToken)
    {
        if (runner.IsActive(jobId))
            return true;
        await using var db = database.CreateContext();
        return await db.AgentRuns.AnyAsync(r => r.JobId == jobId && r.EndStatus == RunEndStatus.Running, cancellationToken).ConfigureAwait(false);
    }

    private static ActionResult Refused(Job job, string message) => new(ActionStatus.Conflict, message) { Job = job };

    private static ActionResult RunActive(Job job) => Refused(job, $"a run of job {job.Id} is active");

    /// <summary>A stage as the board writes it.</summary>
    private static string Word(JobStage stage) => stage switch
    {
        JobStage.NeedsHuman => "needs-human",
        _ => stage.ToString().ToLowerInvariant(),
    };

    private async Task<Job?> ReadAsync(string jobId, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
    }
}
