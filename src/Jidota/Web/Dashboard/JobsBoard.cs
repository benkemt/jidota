using System.Globalization;
using System.Text.Json;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Poller;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Web.Dashboard;

/// <summary>
/// The columns of the Jobs view (ticket 33): the stages a job goes through, as the board of <c>factory.py</c>'s
/// <c>dashboard.html</c> showed them, without its <c>spec</c> column (a job is created and built in one go here).
/// Jobs that wait for a human (needs-human, blocked) are in none of them: they stand out above the columns.
/// </summary>
internal enum BoardColumn
{
    /// <summary>created, build, and rework: the builder works on the job.</summary>
    Build,
    Review,
    Approve,
    Pr,
    Done,

    /// <summary>Not a stage of the ticket's list, but every job has a card (ticket 33): a cancelled job is shown last.</summary>
    Cancelled,
}

/// <summary>One reviewer's verdict in a round, as a card shows it.</summary>
internal sealed record ReviewerChip(string Reviewer, Verdict Verdict);

/// <summary>One review round of a job, with each reviewer's verdict; <see cref="Human"/>: opened by a human rework.</summary>
internal sealed record RoundChips(int Number, bool Human, IReadOnlyList<ReviewerChip> Verdicts);

/// <summary>The draft PR of a job.</summary>
internal sealed record PullRequestLink(int Number, string Url, PullRequestState State);

/// <summary>
/// A job as its card shows it (ticket 33): ticket, spec, repository, round and reviewer verdicts, PR link, cost so far.
/// Every text in it is data from GitHub or from agents: the page renders it as text, never as HTML (§9.2).
/// </summary>
/// <param name="CostSoFar">
/// The sum of the cost of the job's runs (<see cref="RunCosts"/>), an estimate (§11, feature "Cost and time visible per work
/// item"); <c>null</c> while no run has a cost.
/// </param>
internal sealed record JobCard(
    string Id,
    string TicketId,
    string? Key,
    string Title,
    string TicketUrl,
    string SpecTitle,
    string SpecUrl,
    string CodeRepository,
    JobStage Stage,
    int Round,
    string? Reason,
    IReadOnlyList<RoundChips> Rounds,
    PullRequestLink? PullRequest,
    decimal? CostSoFar,
    DateTimeOffset UpdatedAt)
{
    /// <summary>needs-human or blocked: the job waits for a human action (§4).</summary>
    public bool WaitsForHuman => Stage is JobStage.NeedsHuman or JobStage.Blocked;

    /// <summary>The column of the card; <c>null</c> for a job that waits for a human.</summary>
    public BoardColumn? Column => Stage switch
    {
        JobStage.Created or JobStage.Build or JobStage.Rework => BoardColumn.Build,
        JobStage.Review => BoardColumn.Review,
        JobStage.Approve => BoardColumn.Approve,
        JobStage.Pr => BoardColumn.Pr,
        JobStage.Done => BoardColumn.Done,
        JobStage.Cancelled => BoardColumn.Cancelled,
        _ => null,
    };

    /// <summary>approve is allowed on a needs-human job only (§11).</summary>
    public bool CanApprove => Stage == JobStage.NeedsHuman;

    /// <summary>rework is allowed on a needs-human, blocked or pr job (§6, §11).</summary>
    public bool CanRework => Stage is JobStage.NeedsHuman or JobStage.Blocked or JobStage.Pr;

    /// <summary>cancel is for an open job: a done or cancelled one is over.</summary>
    public bool CanCancel => !SchedulerRules.Closed.Contains(Stage);
}

/// <summary>
/// The instance as the top of the Jobs view shows it: the pause (<c>paused: quota</c> until a time, <c>paused: auth</c>), the
/// last quota warning, the drain stop, the running jobs against the parallel-jobs limit, the last poll.
/// </summary>
internal sealed record DashboardStatus(PauseState Pause, bool Stopping, int Running, int Limit, PollResult? LastPoll)
{
    /// <summary><c>running 2 / 3</c>.</summary>
    public string RunningText => $"running {Running} / {Limit}";

    /// <summary><c>paused: quota until &lt;time&gt;</c>, <c>paused: auth</c>, or <c>null</c> when runs are not paused.</summary>
    public string? PauseText => Pause.Paused switch
    {
        PauseReason.Quota => $"paused: quota until {Time(Pause.ResumesAt)}",
        PauseReason.Auth => "paused: auth",
        _ => null,
    };

    /// <summary>The UTC time as <see cref="PauseState.Text"/> writes it.</summary>
    public static string Time(DateTimeOffset? time) =>
        time is { } t ? t.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "Z" : "an unknown time";
}

/// <summary>Every job's card, and the instance status.</summary>
internal sealed record JobsBoard(IReadOnlyList<JobCard> Jobs, DashboardStatus Status)
{
    /// <summary>The jobs that wait for a human, shown above the columns with their reason.</summary>
    public IReadOnlyList<JobCard> Waiting => [.. Jobs.Where(job => job.WaitsForHuman)];

    /// <summary>The cards of one column.</summary>
    public IReadOnlyList<JobCard> In(BoardColumn column) => [.. Jobs.Where(job => job.Column == column)];

    /// <summary>
    /// What the board shows, as one string: two boards with the same fingerprint render the same, so the live feed pushes a
    /// board only when it changed.
    /// </summary>
    public string Fingerprint() => JsonSerializer.Serialize(this, LocalApi.Json);
}

/// <summary>One agent run of a job, as the job panel lists it. The replay of a run is ticket 35.</summary>
/// <param name="Cost">Its own cost (<see cref="RunCosts"/>); <c>null</c>: the run has no cost (not finished, §5).</param>
internal sealed record JobRunRow(
    long Id,
    string Agent,
    int Round,
    int Attempt,
    string? Model,
    RunEndStatus EndStatus,
    decimal? Cost,
    long InputTokens,
    long OutputTokens,
    long? DurationMs,
    DateTimeOffset StartedAt);

/// <summary>A job opened from its card: its card, its branch, its job files and its runs.</summary>
/// <param name="Files">The job files present, relative to the job folder with <c>/</c>: <c>spec.md</c>, <c>build.md</c>,
/// <c>round-&lt;n&gt;/review-&lt;name&gt;.md</c>, <c>decision.md</c>.</param>
internal sealed record JobDetail(JobCard Card, string StartBranch, string Branch, IReadOnlyList<string> Files, IReadOnlyList<JobRunRow> Runs);

/// <summary>
/// The cost of each run (ARCHITECTURE.md §5, §11 Traps): <c>total_cost_usd</c> as reported, except on a <c>--resume</c>,
/// where it counts from the start of the session: the cost of a resumed run is its <c>total_cost_usd</c> minus the one of the
/// previous run of the same session. Adding every run's <c>total_cost_usd</c> would count the builder's first runs again at
/// each rework. A run without <c>result</c> has no cost (§5), and is not a "previous run" to subtract.
/// </summary>
internal static class RunCosts
{
    /// <summary>The run, as far as its cost goes.</summary>
    public sealed record Run(long Id, Guid SessionId, decimal? TotalCostUsd, DateTimeOffset StartedAt);

    /// <summary>Each run's own cost, by run id; <c>null</c> for a run with no cost.</summary>
    public static IReadOnlyDictionary<long, decimal?> Of(IEnumerable<Run> runs)
    {
        var costs = new Dictionary<long, decimal?>();
        foreach (var session in runs.GroupBy(run => run.SessionId))
        {
            decimal? previous = null;
            foreach (var run in session.OrderBy(run => run.StartedAt).ThenBy(run => run.Id))
            {
                costs[run.Id] = run.TotalCostUsd - (previous ?? 0m);
                if (run.TotalCostUsd is not null)
                    previous = run.TotalCostUsd;
            }
        }
        return costs;
    }
}

/// <summary>
/// The jobs query of the Jobs view (ticket 33): every job, oldest first, with its rounds, its PR and its cost so far, read in
/// one context of <see cref="JidotaDatabase"/> (§2.1: no module but <c>Data/</c> holds a <c>DbContext</c> of its own); and one
/// job with its runs and its job files.
/// </summary>
internal sealed class JobsBoardQuery(JidotaDatabase database, JidotaPaths paths)
{
    /// <summary>Every job's card, oldest first.</summary>
    public Task<IReadOnlyList<JobCard>> CardsAsync(CancellationToken cancellationToken = default) =>
        CardsAsync(jobId: null, cancellationToken);

    /// <summary>One job, its runs and its job files; <c>null</c> for an unknown job.</summary>
    public async Task<JobDetail?> JobAsync(string jobId, CancellationToken cancellationToken = default)
    {
        if (!JobNaming.IsJobId(jobId))
            return null;
        var card = (await CardsAsync(jobId, cancellationToken).ConfigureAwait(false)).SingleOrDefault();
        if (card is null)
            return null;

        List<AgentRun> runs;
        string startBranch, branch;
        await using (var db = database.CreateContext())
        {
            var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
            (startBranch, branch) = (job.StartBranch, job.Branch);
            runs = await db.AgentRuns.AsNoTracking().Where(r => r.JobId == jobId)
                .OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }
        var costs = RunCosts.Of(runs.Select(r => new RunCosts.Run(r.Id, r.SessionId, r.TotalCostUsd, r.StartedAt)));
        return new JobDetail(card, startBranch, branch, JobFileList.Of(paths, jobId),
            [.. runs.Select(r => new JobRunRow(r.Id, r.Agent, r.Round, r.Attempt, r.Model, r.EndStatus, costs[r.Id],
                r.InputTokens, r.OutputTokens, r.DurationMs, r.StartedAt))]);
    }

    private async Task<IReadOnlyList<JobCard>> CardsAsync(string? jobId, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => jobId == null || j.Id == jobId)
            .OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var rounds = (await db.ReviewRounds.AsNoTracking()
                .Where(r => jobId == null || r.JobId == jobId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(r => r.JobId);
        // The last PR of a job is the one it delivers to: a PR closed without merge stays, and a rework opens a new one.
        var pullRequests = (await db.PullRequests.AsNoTracking()
                .Where(p => jobId == null || p.JobId == jobId)
                .ToListAsync(cancellationToken).ConfigureAwait(false))
            .GroupBy(p => p.JobId)
            .ToDictionary(g => g.Key, g => g.MaxBy(p => p.Id)!);
        var runs = await db.AgentRuns.AsNoTracking()
            .Where(r => jobId == null || r.JobId == jobId)
            .Select(r => new { r.Id, r.JobId, r.SessionId, r.TotalCostUsd, r.StartedAt })
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var costs = RunCosts.Of(runs.Select(r => new RunCosts.Run(r.Id, r.SessionId, r.TotalCostUsd, r.StartedAt)));
        var costByJob = runs.GroupBy(r => r.JobId).ToDictionary(g => g.Key, g =>
        {
            var own = g.Select(r => costs[r.Id]).Where(c => c is not null).ToList();
            return own.Count > 0 ? own.Sum() : null;
        });

        return [.. jobs.Select(job => new JobCard(
            job.Id, job.TicketId, job.Key, job.Title, job.TicketUrl, job.SpecTitle, job.SpecUrl, job.CodeRepository,
            job.Stage, job.Round, job.Reason,
            [.. rounds[job.Id].OrderBy(r => r.Number).Select(r => new RoundChips(r.Number, r.Human,
                [.. r.Verdicts.Select(v => new ReviewerChip(v.Reviewer, v.Verdict))]))],
            pullRequests.TryGetValue(job.Id, out var pr) ? new PullRequestLink(pr.Number, pr.Url, pr.State) : null,
            costByJob.GetValueOrDefault(job.Id),
            job.UpdatedAt))];
    }
}

/// <summary>
/// The job files the job panel shows (ticket 33): <c>spec.md</c>, <c>build.md</c>, the reviews of each round, <c>decision.md</c>.
/// A file is read only when it is one of that list, so a name sent by the page never opens anything else.
/// </summary>
internal static class JobFileList
{
    /// <summary>The files present, in the order of the job: spec, build, round by round, decision.</summary>
    public static IReadOnlyList<string> Of(JidotaPaths paths, string jobId)
    {
        var folder = JobFiles.JobFolder(paths, jobId);
        if (!Directory.Exists(folder))
            return [];
        var files = new List<string>();
        if (File.Exists(Path.Combine(folder, JobFiles.SpecFile)))
            files.Add(JobFiles.SpecFile);
        if (File.Exists(Path.Combine(folder, JobFiles.BuildFile)))
            files.Add(JobFiles.BuildFile);
        var rounds = Directory.EnumerateDirectories(folder, "round-*")
            .Select(dir => (Dir: dir, Number: int.TryParse(Path.GetFileName(dir)["round-".Length..], NumberStyles.None,
                CultureInfo.InvariantCulture, out var n) ? n : 0))
            .Where(r => r.Number >= 1)
            .OrderBy(r => r.Number);
        foreach (var (dir, number) in rounds)
            files.AddRange(Directory.EnumerateFiles(dir, "review-*.md")
                .Select(Path.GetFileName)
                .Order(StringComparer.Ordinal)
                .Select(name => $"round-{number}/{name}"));
        if (File.Exists(Path.Combine(folder, JobFiles.DecisionFile)))
            files.Add(JobFiles.DecisionFile);
        return files;
    }

    /// <summary>The text of <paramref name="file"/>, one of <see cref="Of"/>; <c>null</c> for any other name.</summary>
    public static async Task<string?> ReadAsync(JidotaPaths paths, string jobId, string file, CancellationToken cancellationToken = default)
    {
        if (!JobNaming.IsJobId(jobId) || !Of(paths, jobId).Contains(file, StringComparer.Ordinal))
            return null;
        var path = Path.Combine([JobFiles.JobFolder(paths, jobId), .. file.Split('/')]);
        return await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// What the Jobs view reads (ticket 33), injected into the page so it can be tested with bUnit against a fake: the board, one
/// job, one job file, and the live feed of the board.
/// </summary>
internal interface IJobsDashboardData
{
    Task<JobsBoard> GetBoardAsync(CancellationToken cancellationToken = default);

    Task<JobDetail?> GetJobAsync(string jobId, CancellationToken cancellationToken = default);

    Task<string?> ReadFileAsync(string jobId, string file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Calls <paramref name="onChange"/> with the new board each time it changes, until the subscription is disposed: the page
    /// re-renders over its SignalR circuit, with no reload.
    /// </summary>
    IDisposable Subscribe(Func<JobsBoard, Task> onChange);
}

/// <summary>
/// The data of the Jobs view in the instance: the cards from the database, the status from <see cref="IInstanceControl"/> (the
/// same as <c>GET /api/status</c>), and a live feed that reads the board again every <see cref="RefreshInterval"/>.
/// </summary>
/// <remarks>
/// The feed reads the database rather than being told of each change: a card changes with a transition, but also with a
/// run's cost, a round's verdict or a PR, written by several modules; one read of a few tables every two seconds, for one
/// user (§1 non-goals), costs less than a notification in each of them.
/// </remarks>
internal sealed class JobsDashboardData(
    JobsBoardQuery query,
    IInstanceControl instance,
    JidotaPaths paths,
    ILogger<JobsDashboardData> logger,
    TimeProvider? clock = null) : IJobsDashboardData
{
    /// <summary>How often the live feed reads the board.</summary>
    public static readonly TimeSpan RefreshInterval = TimeSpan.FromSeconds(2);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<JobsBoard> GetBoardAsync(CancellationToken cancellationToken = default)
    {
        var status = await instance.StatusAsync(cancellationToken).ConfigureAwait(false);
        var cards = await query.CardsAsync(cancellationToken).ConfigureAwait(false);
        return new JobsBoard(cards, new DashboardStatus(status.Pause, status.Stopping, status.RunningJobs, status.ParallelJobs, status.LastPoll));
    }

    public Task<JobDetail?> GetJobAsync(string jobId, CancellationToken cancellationToken = default) =>
        query.JobAsync(jobId, cancellationToken);

    public Task<string?> ReadFileAsync(string jobId, string file, CancellationToken cancellationToken = default) =>
        JobFileList.ReadAsync(paths, jobId, file, cancellationToken);

    public IDisposable Subscribe(Func<JobsBoard, Task> onChange)
    {
        var stop = new CancellationTokenSource();
        _ = FeedAsync(onChange, stop.Token);
        return new Subscription(stop);
    }

    private async Task FeedAsync(Func<JobsBoard, Task> onChange, CancellationToken cancellationToken)
    {
        string? last = null;
        using var timer = new PeriodicTimer(RefreshInterval, _clock);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                try
                {
                    var board = await GetBoardAsync(cancellationToken).ConfigureAwait(false);
                    var fingerprint = board.Fingerprint();
                    if (fingerprint == last)
                        continue;
                    last = fingerprint;
                    await onChange(board).ConfigureAwait(false);
                }
                catch (Exception e) when (e is not OperationCanceledException)
                {
                    // The database restarting or a closed tab: the page keeps its last board, the next tick tries again.
                    logger.LogWarning(e, "Jobs view: the board could not be refreshed: {reason}", e.Message);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // The page is gone.
        }
    }

    // Cancelled, not disposed: the feed may still be between two awaits on its token.
    private sealed class Subscription(CancellationTokenSource stop) : IDisposable
    {
        public void Dispose() => stop.Cancel();
    }
}
