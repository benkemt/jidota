using Jidota.Data;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>
/// The drain stop as the job loop sees it (ARCHITECTURE.md §6 <c>jidota stop</c>, §11 <c>jidota stop</c> during runs; ticket 30):
/// once set, no new job and no new run starts. Runs in progress are never stopped by it: it is not a cancellation of the
/// loops, only a flag each of them reads before starting a run.
/// </summary>
internal sealed class StopSignal
{
    private readonly CancellationTokenSource _stopping = new();

    public bool IsStopping => _stopping.IsCancellationRequested;

    /// <summary>Cancelled when the drain starts: a loop waiting for the end of a pause stops waiting (ticket 28).</summary>
    public CancellationToken Stopping => _stopping.Token;

    public void Stop() => _stopping.Cancel();
}

/// <summary>
/// <c>jidota stop</c> (ARCHITECTURE.md §6, §11; ticket 30), reached through <c>POST /api/stop</c> (ticket 31): no new job
/// and no new run starts; each running run finishes; then the process exits. A job between two runs stays at the stage it
/// was committed at, and carries on at its next step on the next start (<see cref="Recovery"/>).
/// </summary>
internal sealed class DrainStop(StopSignal signal, JobRunner runner, IHostApplicationLifetime lifetime, ILogger<DrainStop> logger)
{
    private readonly object _gate = new();
    private Task? _drain;

    /// <summary>Whether a drain stop has been asked for.</summary>
    public bool IsDraining => signal.IsStopping;

    /// <summary>
    /// Starts the drain, once: a second call returns the same drain. The task ends once every job loop has ended and the
    /// host has been asked to stop.
    /// </summary>
    public Task DrainAsync()
    {
        lock (_gate)
        {
            if (_drain is null)
            {
                // The flag before this returns: once `jidota stop` is answered, the scheduler starts no job, the runner no
                // loop and each loop no run (ticket 30).
                signal.Stop();
                _drain = Task.Run(RunAsync);
            }
            return _drain;
        }
    }

    private async Task RunAsync()
    {
        logger.LogInformation("Drain stop: no new job nor run starts; waiting for {count} job loop(s) to finish their run", runner.ActiveCount);
        await runner.WhenIdleAsync().ConfigureAwait(false);
        logger.LogInformation("Drain stop: every run has finished, the instance stops");
        lifetime.StopApplication();
    }
}

/// <summary>
/// The start and the end of the running instance (ARCHITECTURE.md §7.3, §7.4; ticket 30), a hosted service registered
/// before the poller, so the instance is checked and recovered before its first poll:
/// <list type="number">
/// <item>takes the advisory lock and refuses to run without it, and refuses a database behind its migrations
/// (<see cref="JidotaDatabase.StartInstanceAsync"/>, ticket 11): the host does not start;</item>
/// <item>runs the <see cref="Recovery"/>;</item>
/// <item>holds the lock for as long as the instance runs, and releases it when the host stops.</item>
/// </list>
/// </summary>
internal sealed class InstanceService(JidotaDatabase database, Recovery recovery, ILogger<InstanceService> logger) : IHostedService
{
    private InstanceLock? _lock;

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        // Refused here, the host does not start: two instances never run against one database (§7.4).
        _lock = await database.StartInstanceAsync(cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Instance lock taken");
        try
        {
            await recovery.RunAsync(cancellationToken).ConfigureAwait(false);
        }
        catch
        {
            await ReleaseAsync().ConfigureAwait(false);
            throw;
        }
    }

    public Task StopAsync(CancellationToken cancellationToken) => ReleaseAsync();

    private async Task ReleaseAsync()
    {
        if (Interlocked.Exchange(ref _lock, null) is { } held)
        {
            await held.DisposeAsync().ConfigureAwait(false);
            logger.LogInformation("Instance lock released");
        }
    }
}
