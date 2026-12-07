using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>Drives the loop of each job in the background (ticket 29): what the scheduler starts, a rework, a cancel.</summary>
internal interface IJobRunner
{
    /// <summary>Starts the loop of the job in the background, unless one is running for it already.</summary>
    /// <returns>Whether a loop was started.</returns>
    bool Start(string jobId);

    /// <summary>Whether the loop of the job is running (a run in progress, or between two runs of the loop).</summary>
    bool IsActive(string jobId);

    /// <summary>
    /// Stops the loop of the job: its run in progress is killed with its process tree and ends <c>cancelled</c>
    /// (ticket 18). Returns once the loop has ended.
    /// </summary>
    /// <returns>Whether a loop was running.</returns>
    Task<bool> StopAsync(string jobId);
}

/// <summary>
/// One background loop per job (ARCHITECTURE.md §2.2: the job loop is a background service of the host; ticket 29): the
/// build, review, rework and approve stages of <see cref="AgentStages"/>, each with its own cancellation, so that
/// <c>jidota cancel</c> stops one job's run without touching the others. A job leaves the runner when its loop returns:
/// at <c>pr</c>, at a human, or cancelled.
/// </summary>
/// <remarks>
/// <para>
/// The slots are not checked here: the scheduler checks them before it creates a job (§7.4), and a human rework runs even
/// when they are full (code-factory skill, step 7).
/// </para>
/// <para>
/// During a drain stop (<paramref name="stop"/>, ticket 30) no loop starts: the job stays at its committed stage and the
/// recovery of the next start resumes it.
/// </para>
/// </remarks>
internal sealed class JobRunner(AgentStages stages, ILogger<JobRunner> logger, StopSignal? stop = null) : IJobRunner
{
    private sealed record Loop(Task Task, CancellationTokenSource Cancel);

    private readonly object _gate = new();
    private readonly Dictionary<string, Loop> _loops = new(StringComparer.Ordinal);

    public bool Start(string jobId)
    {
        lock (_gate)
        {
            if (_loops.ContainsKey(jobId))
                return false;
            // Checked under the lock: WhenIdleAsync, which reads the loops under it after the flag is set, never misses one.
            if (stop?.IsStopping == true)
            {
                logger.LogInformation("Job {job}: not started, jidota is stopping; it carries on at the next start", jobId);
                return false;
            }
            var cancel = new CancellationTokenSource();
            // Task.Run: the caller (a poll, an API call) returns at once, without waiting for the first await of the loop.
            var task = Task.Run(() => RunAsync(jobId, cancel.Token));
            _loops[jobId] = new Loop(task, cancel);
            return true;
        }
    }

    public bool IsActive(string jobId)
    {
        lock (_gate)
            return _loops.ContainsKey(jobId);
    }

    /// <summary>The loops running.</summary>
    public int ActiveCount
    {
        get
        {
            lock (_gate)
                return _loops.Count;
        }
    }

    /// <summary>
    /// Returns once no loop runs (the drain stop, ticket 30). Meant for after <see cref="StopSignal.Stop"/>: no loop starts
    /// then, and each loop ends at its next run, so the wait ends once the runs in progress have finished.
    /// </summary>
    public async Task WhenIdleAsync()
    {
        while (true)
        {
            Task[] loops;
            lock (_gate)
                loops = [.. _loops.Values.Select(l => l.Task)];
            if (loops.Length == 0)
                return;
            // RunAsync never throws: it logs what ends the loop.
            await Task.WhenAll(loops).ConfigureAwait(false);
        }
    }

    public async Task<bool> StopAsync(string jobId)
    {
        Loop? loop;
        lock (_gate)
            loop = _loops.GetValueOrDefault(jobId);
        if (loop is null)
            return false;
        await loop.Cancel.CancelAsync().ConfigureAwait(false);
        // RunAsync never throws: it logs what ends the loop.
        await loop.Task.ConfigureAwait(false);
        return true;
    }

    private async Task RunAsync(string jobId, CancellationToken cancellationToken)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = jobId });
        try
        {
            var result = await stages.RunAsync(jobId, cancellationToken).ConfigureAwait(false);
            logger.LogInformation("Job {job}: loop ended ({stop}) at {stage}", jobId, result.Stop, result.Job.Stage);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Stopped between two runs (a git call, a delivery): the job stays where it was committed.
            logger.LogInformation("Job {job}: loop stopped", jobId);
        }
        catch (Exception e)
        {
            // Nothing awaits this task but StopAsync: what ends the loop is logged here, and the job stays at its
            // committed stage, which a restart resumes (ticket 30).
            logger.LogError(e, "Job {job}: loop failed, the job stays at its stage", jobId);
        }
        finally
        {
            // The token source is not disposed: a StopAsync that has just read the loop may still cancel it, and one
            // without a timer holds nothing to release.
            lock (_gate)
                _loops.Remove(jobId);
        }
    }
}
