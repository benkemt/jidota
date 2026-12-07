using Jidota.Agents;
using Jidota.Data;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Tests.Hosts;
using Jidota.Tests.Poller;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jidota.Tests.Jobs;

// Ticket 28: the global pause on quota and auth, and the quota warning, with a clock moved by hand. The job side (the
// job keeps its stage, the cut run starts again, a run in progress goes on) is in AgentStagesTests, Pause_*.
[Trait("Category", "Unit")]
public sealed class PauseControllerTests : IDisposable
{
    private const string Job = "1-T1-first";

    private readonly ManualClock _clock = new();
    private readonly ListLogger<PauseController> _log = new();
    private PauseController? _pause;

    public void Dispose() => _pause?.Dispose();

    private PauseController NewPause(double? threshold = null) => _pause = new PauseController(new JidotaConfig
    {
        Project = "owner/2", IssuesRepository = "owner/specs",
        Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
        QuotaWarningThreshold = threshold,
    }, _log, _clock);

    private DateTimeOffset Now => _clock.GetUtcNow();

    private static AgentRunOutcome Run(RunEndStatus status, RateLimit? rateLimit = null) =>
        new(7, Guid.NewGuid(), new RecordedRun(status, HasResult: true, IsError: false, "success", [], rateLimit, SessionStarted: true));

    private static AgentRunOutcome Quota(DateTimeOffset? resetsAt) => Run(RunEndStatus.Quota, new RateLimit("rejected", resetsAt, null));

    /// <summary>Whether a run waiting now would start, after giving the continuations a moment.</summary>
    private static async Task<bool> StartsAsync(Task waiting)
    {
        await Task.WhenAny(waiting, Task.Delay(200));
        return waiting.IsCompletedSuccessfully;
    }

    private string[] Information => [.. _log.Entries.Where(e => e.Level == LogLevel.Information).Select(e => e.Message)];

    [Fact]
    public void One_controller_is_the_pause_of_the_stages_the_observer_of_the_launcher_and_the_state_of_the_status()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        JidotaHost.ConfigureServices(services);
        services.AddSingleton(new JidotaConfig
        {
            Project = "owner/2", IssuesRepository = "owner/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
        });
        using var provider = services.BuildServiceProvider();

        var pause = provider.GetRequiredService<PauseController>();
        Assert.Same(pause, provider.GetRequiredService<IPauseController>());
        Assert.Same(pause, provider.GetRequiredService<IRateLimitObserver>());
    }

    [Fact]
    public async Task Nothing_holds_runs_at_first()
    {
        var pause = NewPause(threshold: 0.8);

        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        Assert.Equal(new PauseState(null, null, null, 0.8), pause.State);
        Assert.Equal("running", pause.State.Text);
    }

    [Fact]
    public async Task Quota_with_resetsAt_pauses_until_it_and_then_runs_start()
    {
        var pause = NewPause();
        var resetsAt = Now + TimeSpan.FromMinutes(10);

        await pause.ReportAsync(Job, Quota(resetsAt));
        var waiting = pause.WaitUntilRunsAllowedAsync();

        Assert.Equal((PauseReason.Quota, resetsAt), (pause.State.Paused, pause.State.ResumesAt));
        Assert.Equal("paused: quota, until 2026-12-07 08:10:00Z", pause.State.Text);
        Assert.False(await StartsAsync(waiting));

        _clock.Advance(TimeSpan.FromMinutes(9));
        Assert.Equal(PauseReason.Quota, pause.State.Paused);
        Assert.False(await StartsAsync(waiting));

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await StartsAsync(waiting));
        Assert.Equal("running", pause.State.Text);
        Assert.Null(pause.State.ResumesAt);
    }

    [Fact]
    public async Task Quota_without_resetsAt_is_retried_every_30_min()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Quota(null));
        Assert.Equal(Now + TimeSpan.FromMinutes(30), pause.State.ResumesAt);
        _clock.Advance(TimeSpan.FromMinutes(29));
        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));

        // The run started again is rejected again: another 30 min.
        await pause.ReportAsync(Job, Quota(null));
        Assert.Equal(Now + TimeSpan.FromMinutes(30), pause.State.ResumesAt);
        _clock.Advance(TimeSpan.FromMinutes(30));
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task Several_quota_reports_keep_the_latest_resume_time()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromMinutes(20)));
        await pause.ReportAsync("2-T2-second", Quota(Now + TimeSpan.FromMinutes(10)));
        Assert.Equal(Now + TimeSpan.FromMinutes(20), pause.State.ResumesAt);

        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        _clock.Advance(TimeSpan.FromMinutes(10));
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task A_resetsAt_already_past_resumes_at_once()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Quota(Now - TimeSpan.FromMinutes(1)));
        _clock.Advance(TimeSpan.Zero);

        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task Auth_pauses_until_resume_and_the_clock_alone_never_resumes()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Run(RunEndStatus.Auth));
        var waiting = pause.WaitUntilRunsAllowedAsync();
        Assert.Equal((PauseReason.Auth, (DateTimeOffset?)null), (pause.State.Paused, pause.State.ResumesAt));
        Assert.StartsWith("paused: auth", pause.State.Text);

        _clock.Advance(TimeSpan.FromDays(30));
        Assert.False(await StartsAsync(waiting));
        Assert.Equal(PauseReason.Auth, pause.State.Paused);

        Assert.True(pause.Resume());
        Assert.True(await StartsAsync(waiting));
        Assert.Equal("running", pause.State.Text);
        Assert.False(pause.Resume());
    }

    [Fact]
    public async Task A_quota_report_during_an_auth_pause_does_not_end_it_on_time()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Run(RunEndStatus.Auth));
        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromMinutes(10)));
        _clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(PauseReason.Auth, pause.State.Paused);
        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task An_auth_report_during_a_quota_pause_turns_it_into_an_auth_pause()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromMinutes(10)));
        await pause.ReportAsync(Job, Run(RunEndStatus.Auth));
        _clock.Advance(TimeSpan.FromMinutes(10));

        Assert.Equal(PauseReason.Auth, pause.State.Paused);
        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task Resume_also_ends_a_quota_pause()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromHours(3)));

        Assert.True(pause.Resume());
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        // The timer of the ended pause does nothing.
        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromHours(5)));
        _clock.Advance(TimeSpan.FromHours(3));
        Assert.Equal(PauseReason.Quota, pause.State.Paused);
    }

    [Fact]
    public async Task Only_quota_and_auth_pause()
    {
        var pause = NewPause();

        await Assert.ThrowsAsync<ArgumentException>(() => pause.ReportAsync(Job, Run(RunEndStatus.Timeout)));
        Assert.Equal("running", pause.State.Text);
    }

    [Fact]
    public async Task Pause_and_resume_are_logged_as_information()
    {
        var pause = NewPause();

        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromMinutes(10)));
        _clock.Advance(TimeSpan.FromMinutes(10));
        await pause.ReportAsync(Job, Run(RunEndStatus.Auth));
        pause.Resume();

        Assert.Collection(Information,
            m => Assert.StartsWith($"Paused: quota reached by job {Job}, runs start again at ", m),
            m => Assert.Equal("Resumed: quota pause ended at its resume time", m),
            m => Assert.StartsWith($"Paused: the claude session of job {Job} has expired", m),
            m => Assert.Equal("Resumed: auth pause ended by jidota resume", m));
    }

    [Fact]
    public async Task A_cancelled_wait_throws()
    {
        var pause = NewPause();
        await pause.ReportAsync(Job, Run(RunEndStatus.Auth));
        using var cancel = new CancellationTokenSource();

        var waiting = pause.WaitUntilRunsAllowedAsync(cancel.Token);
        await cancel.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
    }

    // --- the quota warning ---------------------------------------------------------------------------

    private static RateLimit Warning(double? utilization, DateTimeOffset? resetsAt = null) => new("allowed_warning", resetsAt, utilization);

    [Fact]
    public async Task A_warning_above_the_threshold_holds_new_runs_until_an_event_below_it()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(0.9));
        var waiting = pause.WaitUntilRunsAllowedAsync();
        Assert.Equal(new QuotaWarning(Now, 0.9, null, Holds: true), pause.State.Warning);
        Assert.Null(pause.State.Paused);
        Assert.False(await StartsAsync(waiting));

        // No time: the clock alone does not end it.
        _clock.Advance(TimeSpan.FromDays(1));
        Assert.False(await StartsAsync(waiting));

        pause.Observe(Warning(0.7));
        Assert.True(await StartsAsync(waiting));
        Assert.Equal(new QuotaWarning(Now, 0.7, null, Holds: false), pause.State.Warning);
    }

    [Fact]
    public async Task A_warning_at_the_threshold_does_not_hold()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(0.8));

        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        Assert.False(pause.State.Warning!.Holds);
    }

    [Fact]
    public async Task An_allowed_event_ends_the_hold()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(0.95));
        pause.Observe(new RateLimit("allowed", Now + TimeSpan.FromHours(5), null));

        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        Assert.Null(pause.State.Warning);
    }

    [Fact]
    public async Task Without_a_threshold_a_warning_is_only_shown()
    {
        var pause = NewPause();

        pause.Observe(Warning(0.99));

        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        Assert.Equal(new QuotaWarning(Now, 0.99, null, Holds: false), pause.State.Warning);
        Assert.Equal("running", pause.State.Text);
    }

    [Fact]
    public async Task A_warning_without_utilization_leaves_the_hold_as_it_is()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(null));
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));

        pause.Observe(Warning(0.9));
        pause.Observe(Warning(null));
        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task The_hold_ends_at_the_warning_resetsAt()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(0.9, Now + TimeSpan.FromHours(2)));
        _clock.Advance(TimeSpan.FromMinutes(119));
        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));

        _clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        Assert.Contains("Resumed: quota warning hold ended at the warning's resetsAt", Information);
    }

    [Fact]
    public async Task Resume_ends_the_hold()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(0.9));

        Assert.True(pause.Resume());
        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }

    [Fact]
    public async Task The_end_of_a_quota_pause_ends_the_hold()
    {
        var pause = NewPause(threshold: 0.8);

        pause.Observe(Warning(0.95));
        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromMinutes(10)));
        _clock.Advance(TimeSpan.FromMinutes(10));

        Assert.True(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
        Assert.Equal("running", pause.State.Text);
    }

    [Fact]
    public async Task During_a_quota_pause_the_end_of_the_hold_does_not_start_runs()
    {
        var pause = NewPause(threshold: 0.8);

        await pause.ReportAsync(Job, Quota(Now + TimeSpan.FromMinutes(10)));
        pause.Observe(Warning(0.95));
        pause.Observe(Warning(0.5));

        Assert.False(await StartsAsync(pause.WaitUntilRunsAllowedAsync()));
    }
}
