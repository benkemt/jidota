using Jidota.Data;
using Jidota.Jobs;
using Jidota.Poller;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Web;

/// <summary>
/// The instance as <c>GET /api/status</c> shows it (ARCHITECTURE.md §6; ticket 31): its pause state (ticket 28), whether a
/// drain stop runs (ticket 30), its open jobs, its slots and its last poll (ticket 27).
/// </summary>
/// <param name="Jobs">The open jobs (not done nor cancelled), oldest first.</param>
/// <param name="RunningJobs">The jobs that take a slot (stages created, build, review, rework, approve: §7.4).</param>
/// <param name="ParallelJobs">The parallel-jobs limit of <c>config.json</c>.</param>
/// <param name="LastPoll"><c>null</c> before the first poll.</param>
internal sealed record InstanceStatus(
    PauseState Pause,
    bool Stopping,
    IReadOnlyList<Job> Jobs,
    int RunningJobs,
    int ParallelJobs,
    PollResult? LastPoll);

/// <summary>
/// The status, the drain stop and the resume, as the local API calls them (ticket 31): <see cref="InstanceControl"/> in the
/// instance, a fake in the tests of the routes.
/// </summary>
internal interface IInstanceControl
{
    Task<InstanceStatus> StatusAsync(CancellationToken cancellationToken = default);

    /// <summary><c>jidota stop</c>: starts the drain stop and returns at once; the process exits once the runs have finished.</summary>
    ActionResult Stop();

    /// <summary><c>jidota resume</c>: ends a pause on quota or auth, and a quota warning hold.</summary>
    ActionResult Resume();
}

/// <summary>
/// The status, <c>jidota stop</c> and <c>jidota resume</c> of the running instance: the same code as the CLI actions, which
/// reach it only through the local API (§6, ticket 32).
/// </summary>
internal sealed class InstanceControl(
    PauseController pause,
    DrainStop drain,
    JobRunner runner,
    PollerService poller,
    JidotaConfig config,
    JidotaDatabase database) : IInstanceControl
{
    public async Task<InstanceStatus> StatusAsync(CancellationToken cancellationToken = default)
    {
        List<Job> jobs;
        await using (var db = database.CreateContext())
        {
            jobs = await db.Jobs.AsNoTracking()
                // Done and cancelled: the stages of SchedulerRules.Closed, written out as the scheduler does, for the SQL.
                .Where(j => j.Stage != JobStage.Done && j.Stage != JobStage.Cancelled)
                .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        return new InstanceStatus(pause.State, drain.IsDraining, jobs, jobs.Count(j => SchedulerRules.Running.Contains(j.Stage)),
            config.ParallelJobs, poller.LastPoll);
    }

    public ActionResult Stop()
    {
        var already = drain.IsDraining;
        // Not awaited: the drain ends when the last run has finished, which may take as long as a run (§6: the CLI gets its
        // terminal back). The host stops itself at the end of it.
        _ = drain.DrainAsync();
        return new ActionResult(ActionStatus.Accepted, already
            ? "jidota is already stopping: it exits once the runs in progress have finished"
            : $"jidota is stopping: no new job nor run starts; it exits once the runs in progress have finished ({runner.ActiveCount} job loop(s))");
    }

    public ActionResult Resume() =>
        pause.Resume()
            ? new ActionResult(ActionStatus.Done, "runs resumed")
            // Nothing held: done all the same, as there is nothing left to resume.
            : new ActionResult(ActionStatus.Done, "runs were not paused: nothing to resume");
}
