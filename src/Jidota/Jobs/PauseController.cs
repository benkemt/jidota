using Jidota.Agents;
using Jidota.Data;
using Jidota.Recording;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>Why no run starts: the subscription quota, or an expired <c>claude</c> session (ARCHITECTURE.md §7.1).</summary>
internal enum PauseReason
{
    Quota,
    Auth,
}

/// <summary>
/// The last <c>allowed_warning</c> event seen (near the limit), shown on the dashboard (ticket 33).
/// </summary>
/// <param name="Utilization">As the event gives it; <c>null</c> when it is not at the top of <c>rate_limit_info</c>.</param>
/// <param name="Holds">Its <see cref="Utilization"/> is above the threshold of <c>config.json</c>: no new run starts.</param>
internal sealed record QuotaWarning(DateTimeOffset At, double? Utilization, DateTimeOffset? ResetsAt, bool Holds);

/// <summary>
/// The pause as <c>jidota status</c> and <c>GET /api/status</c> show it (tickets 31, 32): paused on quota with its
/// resume time, paused on auth, or running; and the last quota warning.
/// </summary>
/// <param name="ResumesAt">When a quota pause ends on its own; <c>null</c> otherwise.</param>
/// <param name="Threshold">The quota warning threshold of <c>config.json</c>; <c>null</c>: warnings are only shown.</param>
internal sealed record PauseState(PauseReason? Paused, DateTimeOffset? ResumesAt, QuotaWarning? Warning, double? Threshold)
{
    /// <summary>Whether a run may start now: no pause, and no warning above the threshold.</summary>
    public bool RunsAllowed => Paused is null && Warning is not { Holds: true };

    /// <summary><c>paused: quota</c> (with the resume time), <c>paused: auth</c>, or <c>running</c> (ticket 28).</summary>
    public string Text => Paused switch
    {
        PauseReason.Quota => $"paused: quota, until {ResumesAt:yyyy-MM-dd HH:mm:ss}Z",
        PauseReason.Auth => "paused: auth, until `jidota resume` after a new `claude` sign-in",
        _ => "running",
    };
}

/// <summary>
/// Told of every <c>rate_limit_event</c> as it is read, whatever the run (ticket 28): the quota warning.
/// </summary>
internal interface IRateLimitObserver
{
    void Observe(RateLimit rateLimit);
}

/// <summary>
/// The global pause on quota and auth (ARCHITECTURE.md §7.1, §8.3; ticket 28). No job is ever sent to needs-human by
/// it: a job keeps its stage, and the run that hit the limit is started again once runs are allowed (see
/// <see cref="AgentStages"/>, which waits on <see cref="WaitUntilRunsAllowedAsync"/> before every run).
/// <list type="bullet">
/// <item><b>Quota</b> (a run ended <c>quota</c>): no run starts until <c>resetsAt</c> of the rejected event, or for 30 min
/// when it gives no time; a run rejected again then pauses again, hence a retry every 30 min. Runs in progress are not
/// stopped.</item>
/// <item><b>Auth</b> (a run ended <c>auth</c>): no run starts until <see cref="Resume"/> (<c>jidota resume</c>, after a new
/// <c>claude</c> sign-in). The clock never ends it: retrying with an expired session cannot succeed.</item>
/// <item><b>Warning</b> (<c>allowed_warning</c>, with <c>utilization</c>): shown; with a threshold in <c>config.json</c>
/// and <c>utilization</c> above it, no new run starts until the next event below it. Those events come only from runs
/// in progress, so the hold also ends at the warning's <c>resetsAt</c> (its window resets), at <see cref="Resume"/>,
/// and when a quota pause ends.</item>
/// </list>
/// The state is held in memory: after a restart of <c>jidota</c>, the next run finds out again (the recovery of
/// ticket 30 starts the jobs at their stage).
/// </summary>
internal sealed class PauseController : IPauseController, IRateLimitObserver, IDisposable
{
    /// <summary>The quota retry when the rejected event gives no <c>resetsAt</c> (§8.3).</summary>
    public static readonly TimeSpan QuotaRetry = TimeSpan.FromMinutes(30);

    private readonly object _gate = new();
    private readonly double? _threshold;
    private readonly ILogger<PauseController> _logger;
    private readonly TimeProvider _clock;

    private PauseReason? _paused;
    private DateTimeOffset? _resumesAt;
    private QuotaWarning? _warning;
    private ITimer? _quotaTimer;
    private ITimer? _warningTimer;

    // Completed and replaced each time runs become allowed: the runs waiting on it start.
    private TaskCompletionSource _allowed = NewSignal();

    public PauseController(JidotaConfig config, ILogger<PauseController> logger, TimeProvider? clock = null)
    {
        _threshold = config.QuotaWarningThreshold;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <summary>The pause now, for <c>jidota status</c>, <c>GET /api/status</c> and the dashboard.</summary>
    public PauseState State
    {
        get
        {
            lock (_gate)
                return Snapshot();
        }
    }

    /// <summary>A run ended <c>quota</c> or <c>auth</c> (ticket 23 reports it): the global pause starts.</summary>
    public Task ReportAsync(string jobId, AgentRunOutcome run, CancellationToken cancellationToken = default)
    {
        switch (run.EndStatus)
        {
            case RunEndStatus.Quota:
                // resetsAt is in seconds since the epoch, read so by the recorder (Fixtures/stream-json/README.md, answer 1).
                PauseOnQuota(jobId, run.Recorded.RateLimit is { Status: "rejected", ResetsAt: { } resetsAt } ? resetsAt : null);
                break;
            case RunEndStatus.Auth:
                PauseOnAuth(jobId);
                break;
            default:
                throw new ArgumentException($"Run {run.RunId} ended {run.EndStatus}: only quota and auth pause.", nameof(run));
        }
        return Task.CompletedTask;
    }

    /// <summary>Returns once a run may start: at once when nothing holds runs, else when the pause or the hold ends.</summary>
    public async Task WaitUntilRunsAllowedAsync(CancellationToken cancellationToken = default)
    {
        while (true)
        {
            Task allowed;
            lock (_gate)
            {
                if (Snapshot().RunsAllowed)
                    return;
                allowed = _allowed.Task;
            }
            await allowed.WaitAsync(cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// <c>jidota resume</c> (§6): ends a pause on quota or auth, and a hold of the quota warning.
    /// </summary>
    /// <returns>Whether anything held runs.</returns>
    public bool Resume()
    {
        lock (_gate)
        {
            var was = Snapshot();
            if (was.RunsAllowed)
                return false;
            if (was.Paused is { } reason)
                EndPause($"{Word(reason)} pause ended by jidota resume");
            if (_warning is { Holds: true })
                EndHold("quota warning hold ended by jidota resume");
            return true;
        }
    }

    /// <summary>Every <c>rate_limit_event</c> of every run, as it is read: the quota warning (§7.1).</summary>
    public void Observe(RateLimit rateLimit)
    {
        lock (_gate)
        {
            switch (rateLimit.Status)
            {
                case "allowed_warning":
                    var holds = _threshold is { } threshold && rateLimit.Utilization is { } used && used > threshold;
                    var held = _warning is { Holds: true };
                    // A warning that gives no utilization says nothing about the threshold: a hold stays as it is.
                    if (rateLimit.Utilization is null)
                        holds = held;
                    _warning = new QuotaWarning(_clock.GetUtcNow(), rateLimit.Utilization, rateLimit.ResetsAt, holds);
                    if (holds && !held)
                        _logger.LogInformation("Quota warning: utilization {utilization} above the threshold {threshold}, no new run starts",
                            rateLimit.Utilization, _threshold);
                    if (holds)
                        ScheduleHoldEnd(rateLimit.ResetsAt);
                    else if (held)
                        EndHold($"quota warning hold ended: utilization {rateLimit.Utilization} at or below the threshold {_threshold}");
                    break;

                case "allowed":
                    // An allowed event is below any threshold: it is no warning (its utilization is not even given, §11).
                    if (_warning is { Holds: true })
                        EndHold("quota warning hold ended: an event allowed without warning");
                    _warning = null;
                    break;

                // rejected: the run ends quota and the pause starts from its report (ReportAsync).
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _quotaTimer?.Dispose();
            _warningTimer?.Dispose();
        }
    }

    // --- pause ------------------------------------------------------------------------------------

    private void PauseOnQuota(string jobId, DateTimeOffset? resetsAt)
    {
        lock (_gate)
        {
            // Auth is ended by a human only: a quota report does not shorten it.
            if (_paused == PauseReason.Auth)
            {
                _logger.LogInformation("Job {job}: run ended quota while paused on auth; the auth pause goes on", jobId);
                return;
            }

            var now = _clock.GetUtcNow();
            var until = resetsAt ?? now + QuotaRetry;
            // Several runs may hit the limit at once: the latest resume time holds.
            if (_paused == PauseReason.Quota && _resumesAt >= until)
                return;
            _paused = PauseReason.Quota;
            _resumesAt = until;
            _quotaTimer?.Dispose();
            _quotaTimer = _clock.CreateTimer(_ => ResumeOnTime(until), null, Due(until, now), Timeout.InfiniteTimeSpan);
            _logger.LogInformation("Paused: quota reached by job {job}, runs start again at {resumesAt}{retry}", jobId, until,
                resetsAt is null ? " (no resetsAt: retried every 30 min)" : "");
        }
    }

    private void PauseOnAuth(string jobId)
    {
        lock (_gate)
        {
            if (_paused == PauseReason.Auth)
                return;
            _paused = PauseReason.Auth;
            _resumesAt = null;
            _quotaTimer?.Dispose();
            _quotaTimer = null;
            _logger.LogInformation("Paused: the claude session of job {job} has expired; runs start again after a new claude sign-in and `jidota resume`",
                jobId);
        }
    }

    private void ResumeOnTime(DateTimeOffset until)
    {
        lock (_gate)
        {
            // A later report moved the resume time, or the pause has already ended or become an auth pause.
            if (_paused != PauseReason.Quota || _resumesAt != until)
                return;
            EndPause("quota pause ended at its resume time");
        }
    }

    /// <summary>Under <see cref="_gate"/>.</summary>
    private void EndPause(string why)
    {
        var reason = _paused;
        _paused = null;
        _resumesAt = null;
        _quotaTimer?.Dispose();
        _quotaTimer = null;
        // The window of a quota pause has reset: a warning of before it says nothing any more.
        if (reason == PauseReason.Quota && _warning is { Holds: true })
            _warning = _warning with { Holds = false };
        _logger.LogInformation("Resumed: {why}", why);
        ReleaseIfAllowed();
    }

    // --- warning hold -----------------------------------------------------------------------------

    /// <summary>Under <see cref="_gate"/>: the hold ends at the warning's <c>resetsAt</c>, when it gives one.</summary>
    private void ScheduleHoldEnd(DateTimeOffset? resetsAt)
    {
        _warningTimer?.Dispose();
        _warningTimer = null;
        if (resetsAt is not { } at)
            return;
        var warning = _warning;
        _warningTimer = _clock.CreateTimer(_ =>
        {
            lock (_gate)
            {
                if (ReferenceEquals(_warning, warning) && _warning is { Holds: true })
                    EndHold("quota warning hold ended at the warning's resetsAt");
            }
        }, null, Due(at, _clock.GetUtcNow()), Timeout.InfiniteTimeSpan);
    }

    /// <summary>Under <see cref="_gate"/>.</summary>
    private void EndHold(string why)
    {
        if (_warning is { } warning)
            _warning = warning with { Holds = false };
        _warningTimer?.Dispose();
        _warningTimer = null;
        _logger.LogInformation("Resumed: {why}", why);
        ReleaseIfAllowed();
    }

    // --- helpers ----------------------------------------------------------------------------------

    /// <summary>Under <see cref="_gate"/>: wakes the waiting runs once nothing holds them.</summary>
    private void ReleaseIfAllowed()
    {
        if (!Snapshot().RunsAllowed)
            return;
        _allowed.TrySetResult();
        _allowed = NewSignal();
    }

    private PauseState Snapshot() => new(_paused, _resumesAt, _warning, _threshold);

    private static TimeSpan Due(DateTimeOffset at, DateTimeOffset now) => at > now ? at - now : TimeSpan.Zero;

    private static string Word(PauseReason reason) => reason == PauseReason.Quota ? "quota" : "auth";

    private static TaskCompletionSource NewSignal() => new(TaskCreationOptions.RunContinuationsAsynchronously);
}
