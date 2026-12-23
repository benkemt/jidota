using Jidota.Agents;
using Jidota.Data;
using Jidota.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>
/// The global pause (ARCHITECTURE.md §7.1; <see cref="PauseController"/>, ticket 28). Told of every run that ended
/// <c>quota</c> or <c>auth</c>; the job of that run stays at its stage, and its run is started again once
/// <see cref="WaitUntilRunsAllowedAsync"/> lets it.
/// </summary>
internal interface IPauseController
{
    Task ReportAsync(string jobId, AgentRunOutcome run, CancellationToken cancellationToken = default);

    /// <summary>Returns once a run may start: no pause on quota or auth, no quota warning above the threshold.</summary>
    Task WaitUntilRunsAllowedAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// The pr stage of a job (ARCHITECTURE.md §4): push <c>factory/&lt;job-id&gt;</c>, open or update the draft PR.
/// Implemented by ticket 24. The agent stages call it once the job is committed at stage <c>pr</c>;
/// <paramref name="escalated"/> puts the reasons of <c>decision.md</c> on top of the PR.
/// </summary>
internal interface IPullRequestStage
{
    Task DeliverAsync(string jobId, bool escalated, CancellationToken cancellationToken = default);
}

/// <summary>Why <see cref="AgentStages.RunAsync"/> returned.</summary>
internal enum StagesStop
{
    /// <summary>The job is at <c>pr</c>, its delivery done (ticket 24).</summary>
    Pr,

    NeedsHuman,
    Blocked,

    /// <summary>A run was cancelled (<c>jidota cancel</c>, ticket 29): the job stays at its stage.</summary>
    Cancelled,

    /// <summary>The job was at no stage of this loop (created, pr, blocked, needs-human, done, cancelled).</summary>
    NotRunning,

    /// <summary>
    /// A drain stop (<c>jidota stop</c>, ticket 30) came before the next run: the job stays at the stage it is committed at,
    /// and carries on at its next step on the next start.
    /// </summary>
    Stopped,
}

/// <summary>Where the loop left the job, as stored.</summary>
internal sealed record StagesResult(Job Job, StagesStop Stop);

/// <summary>
/// The build, review, rework and approve stages of a job (ARCHITECTURE.md §2 The loop is code, §4 The job state
/// machine, §7.1, §7.4; ticket 23): starts the agents and routes on the first line of their files.
/// <list type="bullet">
/// <item>Each transition is committed (stage, job event, Status to write) before the next run starts
/// (Invariant 4): it goes through <see cref="StatusWriter.TransitionAsync"/>, which commits, then writes the Status.</item>
/// <item>The next stage comes only from the first line of <c>build.md</c>, the reviews and <c>decision.md</c>
/// (Invariant 6, <see cref="JobFiles"/>); the reply of an agent is never read.</item>
/// <item>Only the reviewers of one round run in parallel; nothing else of a job does (§7.4).</item>
/// </list>
/// What a step has already run is read from <c>agent_runs</c>, not kept in memory: one step is one agent in one
/// round (<c>builder</c> round 0 for the build, round n for the rework of round n; each reviewer and the
/// approver in round n), so a job resumed after a restart (ticket 30) keeps its restarts and send-backs.
/// <para>
/// A drain stop (<paramref name="stop"/>, ticket 30) never interrupts a run: the loop ends before the next run starts.
/// </para>
/// </summary>
internal sealed class AgentStages(
    AgentLauncher launcher,
    JidotaDatabase database,
    StatusWriter status,
    JidotaConfig config,
    JidotaPaths paths,
    IPauseController pause,
    IPullRequestStage pullRequest,
    ILogger<AgentStages> logger,
    StopSignal? stop = null)
{
    /// <summary>Run end statuses restarted once, then needs-human (§7.1).</summary>
    private static readonly HashSet<RunEndStatus> RunFailures = [RunEndStatus.Timeout, RunEndStatus.Budget, RunEndStatus.Crashed];

    /// <summary>
    /// Drives the job from its stage (build, review, rework or approve) until it reaches <c>pr</c>, a human, or a
    /// cancel stops it. A pause on quota or auth does not stop it: the job waits at its stage (ticket 28).
    /// </summary>
    public async Task<StagesResult> RunAsync(string jobId, CancellationToken cancellationToken = default)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = jobId });
        while (true)
        {
            var job = await ReadAsync(jobId, cancellationToken).ConfigureAwait(false);
            StagesStop? stop = job.Stage switch
            {
                JobStage.Build => await BuildAsync(job, cancellationToken).ConfigureAwait(false),
                JobStage.Review => await ReviewAsync(job, cancellationToken).ConfigureAwait(false),
                JobStage.Rework => await ReworkAsync(job, cancellationToken).ConfigureAwait(false),
                JobStage.Approve => await ApproveAsync(job, cancellationToken).ConfigureAwait(false),
                _ => StagesStop.NotRunning,
            };
            if (stop is { } stopped)
                return new StagesResult(await ReadAsync(jobId, cancellationToken).ConfigureAwait(false), stopped);
        }
    }

    // --- stages ----------------------------------------------------------------------------------
    // Each returns null once it has committed the transition to the next stage of this loop, or why the loop stops.

    /// <summary>build: the builder in mode build; <c>STATUS: DONE</c> → review(1), <c>STATUS: BLOCKED</c> → blocked.</summary>
    private Task<StagesStop?> BuildAsync(Job job, CancellationToken cancellationToken) =>
        BuilderAsync(job, _ => new AgentStep.Build(), nextRound: 1, cancellationToken);

    /// <summary>
    /// rework: resumes the builder session in mode rework with the round folder; a fresh builder when there is no
    /// session to resume or it cannot be resumed. Then routed on <c>build.md</c> as a build is (the builder rewrites
    /// its first line to the status of the round, builder.md; code-factory skill, step 4): <c>STATUS: DONE</c> →
    /// review(n+1), <c>STATUS: BLOCKED</c> → blocked.
    /// </summary>
    private Task<StagesStop?> ReworkAsync(Job job, CancellationToken cancellationToken) =>
        BuilderAsync(job, session => new AgentStep.Rework(job.Round, session), nextRound: job.Round + 1, cancellationToken);

    private async Task<StagesStop?> BuilderAsync(Job job, Func<Guid?, AgentStep> stepOf, int nextRound, CancellationToken cancellationToken)
    {
        var jobFolder = JobFiles.JobFolder(paths, job.Id);
        while (true)
        {
            var run = await RunStepAsync(job, stepOf, cancellationToken).ConfigureAwait(false);
            if (run.Stop is { } stop)
                return await StopAsync(job.Id, stop, run.Reason, cancellationToken).ConfigureAwait(false);

            var build = JobFiles.ReadBuild(jobFolder);
            if (build is BuildStatus.Done or BuildStatus.Blocked)
            {
                var buildMd = await File.ReadAllTextAsync(Path.Combine(jobFolder, JobFiles.BuildFile), cancellationToken).ConfigureAwait(false);
                // The test counts of the build and of every round so far (ticket 25), committed with the transition.
                Func<JidotaDbContext, CancellationToken, Task> testCounts = (db, ct) => JobResults.StoreTestCountsAsync(db, job.Id, buildMd, ct);
                if (build == BuildStatus.Done)
                {
                    await TransitionAsync(job.Id, JobStage.Review, round: nextRound, reason: null, cancellationToken, testCounts).ConfigureAwait(false);
                    return null;
                }

                // "<pass>: <reason>", one line, from build.md (ticket 19).
                await TransitionAsync(job.Id, JobStage.Blocked, round: null, JobFiles.BlockedReason(buildMd), cancellationToken, testCounts)
                    .ConfigureAwait(false);
                return StagesStop.Blocked;
            }

            // Missing or malformed: sent back once, the second time needs-human (ticket 20).
            var sendBack = RoundRules.SendBackOnce("builder", JobFiles.BuildFile, RoundRules.ProblemOf(build)!.Value,
                alreadySentBack: await FinishedRunsAsync(job.Id, run.Step!, cancellationToken).ConfigureAwait(false) >= 2);
            if (sendBack.ToNeedsHuman)
                return await StopAsync(job.Id, StagesStop.NeedsHuman, sendBack.NeedsHumanReason, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Job {job}: builder sent back once, {file} {problem}", job.Id, JobFiles.BuildFile, sendBack.Problem);
        }
    }

    /// <summary>
    /// review(n): creates <c>round-&lt;n&gt;/</c>, starts every configured reviewer at once and waits for all, then
    /// applies the round rules (ticket 20). A reviewer that left its file missing or malformed is sent back once;
    /// the round is decided again when it returns.
    /// </summary>
    private async Task<StagesStop?> ReviewAsync(Job job, CancellationToken cancellationToken)
    {
        var round = job.Round;
        var jobFolder = JobFiles.JobFolder(paths, job.Id);
        JobFiles.CreateRoundFolder(jobFolder, round);

        while (true)
        {
            List<ReviewRound> earlier;
            HashSet<string> sentBack;
            await using (var db = database.CreateContext())
            {
                earlier = await db.ReviewRounds.AsNoTracking().Where(r => r.JobId == job.Id && r.Number < round)
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                // A reviewer with two finished runs in this round has been sent back once already.
                var finished = await db.AgentRuns.AsNoTracking()
                    .Where(r => r.JobId == job.Id && r.Round == round && r.EndStatus == RunEndStatus.Finished)
                    .GroupBy(r => r.Agent).Select(g => new { Agent = g.Key, Count = g.Count() })
                    .ToListAsync(cancellationToken).ConfigureAwait(false);
                sentBack = [.. config.Reviewers.Where(name => finished.Any(f => f.Agent == RoundRules.ReviewerAgent(name) && f.Count >= 2))];
            }

            var files = RoundRules.Read(jobFolder, round, config.Reviewers);
            var outcome = RoundRules.Decide(files, config.MaxReworkRounds, earlier, sentBack);
            switch (outcome.Next)
            {
                case RoundNext.Approve:
                    await TransitionAsync(job.Id, JobStage.Approve, round: null, reason: null, cancellationToken, StoreRound(job.Id, outcome)).ConfigureAwait(false);
                    return null;

                case RoundNext.Rework:
                    await TransitionAsync(job.Id, JobStage.Rework, round: null, reason: null, cancellationToken, StoreRound(job.Id, outcome)).ConfigureAwait(false);
                    return null;

                case RoundNext.NeedsHuman:
                    await TransitionAsync(job.Id, JobStage.NeedsHuman, round: null, outcome.Reason, cancellationToken, StoreRound(job.Id, outcome)).ConfigureAwait(false);
                    return StagesStop.NeedsHuman;
            }

            // wait / resend: the reviewers whose file is missing (all of them when the round opens) or malformed.
            await database.InTransactionAsync((db, ct) => RoundRules.StoreAsync(db, job.Id, outcome, ct), cancellationToken).ConfigureAwait(false);
            var toRun = outcome.Missing.Concat(outcome.Invalid).ToList();
            // Only the reviewers of a round run in parallel (§7.4); the round is decided once all have returned.
            var runs = await Task.WhenAll(toRun.Select(name =>
                RunStepAsync(job, _ => new AgentStep.Review(name, round), cancellationToken))).ConfigureAwait(false);

            // A cancel stops the job where it is; then a reviewer for a human; then a drain stop, which leaves the round to be
            // decided again at the next start, from the files of the reviewers that ran (ticket 30).
            if (runs.FirstOrDefault(r => r.Stop == StagesStop.Cancelled) is not null)
                return StagesStop.Cancelled;
            if (runs.FirstOrDefault(r => r.Stop == StagesStop.NeedsHuman) is { } human)
                return await StopAsync(job.Id, StagesStop.NeedsHuman, human.Reason, cancellationToken).ConfigureAwait(false);
            if (runs.Any(r => r.Stop == StagesStop.Stopped))
                return StagesStop.Stopped;
        }
    }

    /// <summary>
    /// approve: the approver; <c>APPROVE</c> → pr; <c>ESCALATE</c> → pr with the reasons on top, then needs-human,
    /// with the first reason of <c>decision.md</c> (code-factory skill, step 5).
    /// </summary>
    private async Task<StagesStop?> ApproveAsync(Job job, CancellationToken cancellationToken)
    {
        var jobFolder = JobFiles.JobFolder(paths, job.Id);
        while (true)
        {
            var run = await RunStepAsync(job, _ => new AgentStep.Approve(job.Round), cancellationToken).ConfigureAwait(false);
            if (run.Stop is { } stop)
                return await StopAsync(job.Id, stop, run.Reason, cancellationToken).ConfigureAwait(false);

            var decision = JobFiles.ReadDecision(jobFolder);
            var decisionMd = decision is ApproverDecision.Approve or ApproverDecision.Escalate
                ? await File.ReadAllTextAsync(Path.Combine(jobFolder, JobFiles.DecisionFile), cancellationToken).ConfigureAwait(false)
                : "";
            // The approver's decision and its first reason (ticket 25), committed with the transition to pr.
            Func<JidotaDbContext, CancellationToken, Task> stored = (db, ct) => JobResults.StoreDecisionAsync(db, job.Id, decision, decisionMd, ct);
            switch (decision)
            {
                case ApproverDecision.Approve:
                    await TransitionAsync(job.Id, JobStage.Pr, round: null, reason: null, cancellationToken, stored).ConfigureAwait(false);
                    await pullRequest.DeliverAsync(job.Id, escalated: false, cancellationToken).ConfigureAwait(false);
                    return StagesStop.Pr;

                case ApproverDecision.Escalate:
                    var reason = JobFiles.EscalateReason(decisionMd);
                    await TransitionAsync(job.Id, JobStage.Pr, round: null, reason, cancellationToken, stored).ConfigureAwait(false);
                    await pullRequest.DeliverAsync(job.Id, escalated: true, cancellationToken).ConfigureAwait(false);
                    // A delivery that failed has already sent the job to needs-human with its own reason (ticket 24).
                    if ((await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false)).Stage == JobStage.Pr)
                        await TransitionAsync(job.Id, JobStage.NeedsHuman, round: null, reason, cancellationToken).ConfigureAwait(false);
                    return StagesStop.NeedsHuman;
            }

            var sendBack = RoundRules.SendBackOnce("approver", JobFiles.DecisionFile, RoundRules.ProblemOf(decision)!.Value,
                alreadySentBack: await FinishedRunsAsync(job.Id, run.Step!, cancellationToken).ConfigureAwait(false) >= 2);
            if (sendBack.ToNeedsHuman)
                return await StopAsync(job.Id, StagesStop.NeedsHuman, sendBack.NeedsHumanReason, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Job {job}: approver sent back once, {file} {problem}", job.Id, JobFiles.DecisionFile, sendBack.Problem);
        }
    }

    // --- one step, with the run retries of §7.1 ---------------------------------------------------

    /// <summary>
    /// How a step ended: finished (<see cref="Stop"/> is <c>null</c>: read its file), or why the job stops.
    /// <see cref="Step"/> is the step as last run (a rework may have turned into a fresh builder).
    /// </summary>
    private sealed record StepRun(AgentStep? Step, StagesStop? Stop, string? Reason);

    /// <summary>
    /// Runs one step until a run of it finishes, by the rules of §7.1: <c>timeout</c>, <c>budget</c> and
    /// <c>crashed</c> restart it once, the second failure sends the job to needs-human; <c>permission_denied</c>
    /// sends it there at once with the denied tool and its input, unless the builder finished its work without the
    /// denied call (<see cref="BuilderDoneDespiteDenial"/>); <c>quota</c> and <c>auth</c> are reported to the
    /// pause controller, the job stays at its stage, and the run is started again once the pause ends, not counted as
    /// a failure (ticket 28). No run starts while the pause controller holds runs. Each restart is a new
    /// <c>agent_runs</c> row, with the next attempt. <paramref name="stepOf"/> builds the step from the builder
    /// session to resume.
    /// </summary>
    private async Task<StepRun> RunStepAsync(Job job, Func<Guid?, AgentStep> stepOf, CancellationToken cancellationToken)
    {
        var session = (await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false)).BuilderSessionId;
        var step = stepOf(session);
        // Runs of this call that were a --resume that could not start its session: not failures of the step. Known
        // here only; after a restart of jidota (ticket 30) such a run counts as a failure, which can only send the
        // job to a human sooner, never restart a step more than once.
        var notResumed = new HashSet<long>();
        while (true)
        {
            // No run starts during a pause on quota or auth, or above the quota warning threshold (§7.1, ticket 28);
            // runs in progress are not stopped. A cancel while waiting stops the job where it is, as during a run; so does
            // a drain stop, which would otherwise wait for the end of the pause (ticket 30).
            using (var wait = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, stop?.Stopping ?? CancellationToken.None))
            {
                try
                {
                    await pause.WaitUntilRunsAllowedAsync(wait.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    return new StepRun(step, StagesStop.Cancelled, null);
                }
                catch (OperationCanceledException) when (stop?.IsStopping == true)
                {
                }
            }

            // jidota stop: no new run starts, the job stays at its committed stage (§6, ticket 30).
            if (stop?.IsStopping == true)
            {
                logger.LogInformation("Job {job}: jidota is stopping, {agent} not started; the job carries on at the next start", job.Id, step.Agent);
                return new StepRun(step, StagesStop.Stopped, null);
            }

            var history = await HistoryAsync(job.Id, step, cancellationToken).ConfigureAwait(false);
            // A step that has failed twice never runs a third time (§7.1). Within one loop the second failure returns below;
            // a step found here with two is one resumed after a crash of jidota, whose run the recovery closed crashed
            // (ticket 30): that is its second failure.
            var failed = history.Where(r => RunFailures.Contains(r.EndStatus) && !notResumed.Contains(r.Id)).ToList();
            if (failed.Count >= 2)
                return new StepRun(step, StagesStop.NeedsHuman, $"{step.Agent}: run ended {Word(failed[^1].EndStatus)} after one restart");

            // What build.md held before the run: a STATUS: DONE left by an earlier round is not this run's.
            var buildBefore = step.Agent == "builder" ? await BuildTextAsync(job.Id, cancellationToken).ConfigureAwait(false) : null;

            // Every run of the step counts: restarts, send-backs and runs cut by a pause.
            var outcome = await launcher.RunAsync(job, step, attempt: history.Count + 1, cancellationToken).ConfigureAwait(false);
            var status = outcome.EndStatus;

            if (step is AgentStep.Rework { BuilderSessionId: not null } && CouldNotResume(outcome.Recorded))
            {
                // §7.1: a builder session that cannot be resumed gives a fresh builder with the same task, whose
                // session id is stored. Not a failure of the step: the fresh builder keeps its one restart.
                logger.LogWarning("Job {job}: builder session {session} cannot be resumed, starting a fresh builder", job.Id, outcome.SessionId);
                notResumed.Add(outcome.RunId);
                step = stepOf(null);
                continue;
            }

            if (step.Agent == "builder")
                await StoreBuilderSessionAsync(job.Id, outcome.SessionId, cancellationToken).ConfigureAwait(false);

            switch (status)
            {
                case RunEndStatus.Finished:
                    return new StepRun(step, null, null);

                case RunEndStatus.Cancelled:
                    return new StepRun(step, StagesStop.Cancelled, null);

                case RunEndStatus.Quota or RunEndStatus.Auth:
                    // Never needs-human (§7.1): the job stays at its stage and the step starts again after the pause, at
                    // the top of this loop. Not a failure: it does not use the step's one restart.
                    logger.LogWarning("Job {job}: {agent} run ended {status}, the job stays at its stage until the pause ends",
                        job.Id, step.Agent, status);
                    await pause.ReportAsync(job.Id, outcome, cancellationToken).ConfigureAwait(false);
                    if (step is AgentStep.Rework)
                        // As for a restart: the rework resumes the builder session as it now is.
                        step = stepOf((await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false)).BuilderSessionId);
                    continue;

                case RunEndStatus.PermissionDenied when step.Agent == "builder" && BuilderDoneDespiteDenial(job.Id, outcome.Recorded,
                    buildBefore, await BuildTextAsync(job.Id, CancellationToken.None).ConfigureAwait(false)):
                    // The run keeps its end status in agent_runs, and the reviewers check the work.
                    logger.LogWarning("Job {job}: builder finished despite a denial, the job goes on: {denials}",
                        job.Id, PermissionDenied(step.Agent, outcome.Recorded.PermissionDenials));
                    return new StepRun(step, null, null);

                case RunEndStatus.PermissionDenied:
                    return new StepRun(step, StagesStop.NeedsHuman, PermissionDenied(step.Agent, outcome.Recorded.PermissionDenials));
            }

            if (!RunFailures.Contains(status))
                throw new InvalidOperationException($"Run {outcome.RunId} ended {status}, which no rule routes.");

            // One restart per step, whatever the failure: this one included, a resume that never started excluded.
            var failures = history.Count(r => RunFailures.Contains(r.EndStatus) && !notResumed.Contains(r.Id)) + 1;
            if (failures >= 2)
                return new StepRun(step, StagesStop.NeedsHuman, $"{step.Agent}: run ended {Word(status)} after one restart");
            logger.LogWarning("Job {job}: {agent} run ended {status}, restarted once", job.Id, step.Agent, status);
            if (step is AgentStep.Rework)
                // A restarted rework resumes the builder session as it now is (a fresh builder's, if one was started).
                step = stepOf((await ReadAsync(job.Id, cancellationToken).ConfigureAwait(false)).BuilderSessionId);
        }
    }

    /// <summary>
    /// A <c>--resume</c> that never started its session: the process ended <c>crashed</c> without a
    /// <c>system</c> / <c>init</c> line (<c>claude</c> refuses an unknown session before it starts).
    /// </summary>
    private static bool CouldNotResume(RecordedRun recorded) => recorded.EndStatus == RunEndStatus.Crashed && !recorded.SessionStarted;

    /// <summary>The runs of the step so far, in order.</summary>
    private async Task<List<(long Id, RunEndStatus EndStatus)>> HistoryAsync(string jobId, AgentStep step, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        var runs = await db.AgentRuns.AsNoTracking()
            .Where(r => r.JobId == jobId && r.Agent == step.Agent && r.Round == step.Round).OrderBy(r => r.Id)
            .Select(r => new { r.Id, r.EndStatus })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. runs.Select(r => (r.Id, r.EndStatus))];
    }

    private async Task<int> FinishedRunsAsync(string jobId, AgentStep step, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        return await db.AgentRuns.CountAsync(r => r.JobId == jobId && r.Agent == step.Agent && r.Round == step.Round
            && r.EndStatus == RunEndStatus.Finished, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The builder session a rework resumes: the last builder run's, a fresh builder's included.</summary>
    private async Task StoreBuilderSessionAsync(string jobId, Guid sessionId, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        await db.Jobs.Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.BuilderSessionId, sessionId), cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Whether the builder finished its work without the calls that were denied (§7.1): the run itself succeeded, and it
    /// wrote <c>build.md</c> with <c>STATUS: DONE</c>. Only the builder: its work is checked after it, by the reviewers,
    /// while a reviewer or the approver that was denied a check has no one after it to make that check.
    /// A denial hides the other ends of a run (<see cref="RunRecorder"/>), hence the look at its result and rate limit.
    /// </summary>
    private bool BuilderDoneDespiteDenial(string jobId, RecordedRun recorded, string? buildBefore, string? buildAfter) =>
        recorded is { IsError: false, Subtype: "success" }
        && recorded.RateLimit is not { Status: "rejected" }
        && buildAfter != buildBefore
        && JobFiles.ReadBuild(JobFiles.JobFolder(paths, jobId)) == BuildStatus.Done;

    /// <summary>The text of <c>build.md</c>, or <c>null</c> when there is none.</summary>
    private async Task<string?> BuildTextAsync(string jobId, CancellationToken cancellationToken)
    {
        var path = Path.Combine(JobFiles.JobFolder(paths, jobId), JobFiles.BuildFile);
        return File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false) : null;
    }

    /// <summary>The needs-human reason of a denied permission: each denied tool with its input (masked by the recorder).</summary>
    private static string PermissionDenied(string agent, IReadOnlyList<PermissionDenial> denials) =>
        $"{agent}: permission denied: " + (denials.Count == 0
            ? "no tool named"
            : string.Join("; ", denials.Select(d => $"{d.ToolName} {d.ToolInput}")));

    private static string Word(RunEndStatus status) => status switch
    {
        RunEndStatus.Timeout => "timeout",
        RunEndStatus.Budget => "budget",
        RunEndStatus.Crashed => "crashed",
        _ => status.ToString().ToLowerInvariant(),
    };

    // --- transitions -----------------------------------------------------------------------------

    /// <summary>needs-human with its reason; any other stop leaves the job at its stage.</summary>
    private async Task<StagesStop?> StopAsync(string jobId, StagesStop stop, string? reason, CancellationToken cancellationToken)
    {
        if (stop == StagesStop.NeedsHuman)
            await TransitionAsync(jobId, JobStage.NeedsHuman, round: null, reason, cancellationToken).ConfigureAwait(false);
        return stop;
    }

    /// <summary>
    /// Commits the transition (with what <paramref name="alsoInTransaction"/> stores: the round's verdicts, a part of
    /// the job result; §5 Integrity), then writes the Status: both before the next run starts (Invariant 4).
    /// </summary>
    private async Task TransitionAsync(string jobId, JobStage to, int? round, string? reason, CancellationToken cancellationToken,
        Func<JidotaDbContext, CancellationToken, Task>? alsoInTransaction = null)
    {
        await status.TransitionAsync(new JobTransition { JobId = jobId, To = to, Round = round, Reason = reason },
            alsoInTransaction, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Job {job} → {stage}{reason}", jobId, to, reason is null ? "" : ": " + reason);
    }

    /// <summary>The verdicts of a round (ticket 20), stored with the transition it decides.</summary>
    private static Func<JidotaDbContext, CancellationToken, Task> StoreRound(string jobId, RoundOutcome outcome) =>
        (db, ct) => RoundRules.StoreAsync(db, jobId, outcome, ct);

    private async Task<Job> ReadAsync(string jobId, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        return await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false)
               ?? throw new InvalidOperationException($"No job {jobId}.");
    }
}
