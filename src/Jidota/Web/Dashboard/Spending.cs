using System.Globalization;
using Jidota.Data;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Web.Dashboard;

/// <summary>
/// Cost, tokens and time of a set of runs (ticket 34). Cost is <c>total_cost_usd</c> as <c>claude -p</c> reports it, an
/// estimate on a subscription, not a bill; <c>null</c> when none of the runs has one.
/// </summary>
/// <param name="WallClockMs"><c>duration_ms</c> of the runs that finished; for the others, from their start to their end (or
/// to now, for a run still running): a run that did not finish counts its time too.</param>
/// <param name="ApiMs"><c>duration_api_ms</c>; a run that did not finish has none, and adds nothing.</param>
/// <param name="RunsWithoutCost">The runs that did not finish: they have no cost (§5), but their tokens and time count.</param>
internal sealed record Totals(
    decimal? Cost,
    long InputTokens,
    long OutputTokens,
    long CacheCreationTokens,
    long CacheReadTokens,
    long WallClockMs,
    long ApiMs,
    int Runs,
    int RunsWithoutCost)
{
    public static readonly Totals Zero = new(null, 0, 0, 0, 0, 0, 0, 0, 0);

    public static Totals Sum(IEnumerable<Totals> parts) => parts.Aggregate(Zero, (sum, part) => new Totals(
        sum.Cost is null && part.Cost is null ? null : (sum.Cost ?? 0m) + (part.Cost ?? 0m),
        sum.InputTokens + part.InputTokens,
        sum.OutputTokens + part.OutputTokens,
        sum.CacheCreationTokens + part.CacheCreationTokens,
        sum.CacheReadTokens + part.CacheReadTokens,
        sum.WallClockMs + part.WallClockMs,
        sum.ApiMs + part.ApiMs,
        sum.Runs + part.Runs,
        sum.RunsWithoutCost + part.RunsWithoutCost));
}

/// <summary>One agent run. <see cref="Totals.Cost"/> is its own cost (<see cref="RunCosts"/>), <c>null</c> when it did not finish.</summary>
internal sealed record RunSpending(long RunId, string Agent, int Round, int Attempt, RunEndStatus EndStatus, DateTimeOffset StartedAt, Totals Totals);

/// <summary>One agent of a job: its runs, in order.</summary>
internal sealed record AgentSpending(string Agent, Totals Totals, IReadOnlyList<RunSpending> Runs);

/// <summary>One job, by agent. <see cref="Shared"/>: linked to several <c>(scope)</c> work items, it counts in full for each.</summary>
internal sealed record JobSpending(string JobId, JobStage Stage, bool Shared, Totals Totals, IReadOnlyList<AgentSpending> Agents);

/// <summary>One ticket of a work item, by job. <see cref="Shared"/>: one of its jobs is shared.</summary>
internal sealed record TicketSpending(string TicketUrl, string TicketId, string Title, bool Shared, Totals Totals, IReadOnlyList<JobSpending> Jobs);

/// <summary>
/// One <c>(scope)</c> work item, by ticket, shown with its tracker, id and title only (nothing is read from the tracker, §1
/// non-goal). <see cref="Tracker"/> <c>null</c>: the jobs linked to no work item, so the tree adds up to the grand total.
/// <see cref="Shared"/>: some of its cost is also counted under another work item.
/// </summary>
internal sealed record WorkItemSpending(Tracker? Tracker, string? ItemId, string? Title, bool Shared, Totals Totals, IReadOnlyList<TicketSpending> Tickets);

/// <summary>
/// The Spending view: every work item down to its runs, and the grand total, where every run counts once whatever the number
/// of work items its job is linked to (the sum of the work items is more than it when costs are shared).
/// </summary>
internal sealed record SpendingReport(IReadOnlyList<WorkItemSpending> WorkItems, Totals GrandTotal);

/// <summary>The period of the trend.</summary>
internal enum TrendPeriod
{
    /// <summary>A UTC day.</summary>
    Day,

    /// <summary>An ISO week, Monday to Sunday, in UTC.</summary>
    Week,
}

/// <summary>The totals of the runs started in one period; every run counts once.</summary>
internal sealed record TrendPoint(DateTimeOffset Start, Totals Totals);

/// <summary>What the Spending view reads (ticket 34), injected into the page so it can be tested with bUnit against a fake.</summary>
internal interface ISpendingData
{
    Task<SpendingReport> GetReportAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TrendPoint>> GetTrendAsync(TrendPeriod period, CancellationToken cancellationToken = default);
}

/// <summary>
/// The Spending view from the database (ARCHITECTURE.md §5 Agent run, Work item; §10 Dashboard: what a work item cost; ticket
/// 34): runs, their jobs and the <c>(scope)</c> work items of <c>job_work_items</c>, read in one context of
/// <see cref="JidotaDatabase"/> and added up in memory. The cost of a run follows <see cref="RunCosts"/>: a resumed run's
/// <c>total_cost_usd</c> counts from the start of its session (Fixtures/stream-json/README.md, answer 2).
/// </summary>
internal sealed class SpendingQuery(JidotaDatabase database, TimeProvider? clock = null) : ISpendingData
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    public async Task<SpendingReport> GetReportAsync(CancellationToken cancellationToken = default)
    {
        var data = await ReadAsync(cancellationToken).ConfigureAwait(false);
        var runsByJob = data.Runs.ToLookup(r => data.RunJob[r.RunId]);
        var jobs = data.Jobs.ToDictionary(j => j.Id, StringComparer.Ordinal);

        JobSpending JobOf(Job job)
        {
            var agents = runsByJob[job.Id]
                .GroupBy(r => r.Agent, StringComparer.Ordinal)
                .OrderBy(g => g.Min(r => r.StartedAt))
                .Select(g => new AgentSpending(g.Key, Totals.Sum(g.Select(r => r.Totals)), [.. g.OrderBy(r => r.StartedAt).ThenBy(r => r.RunId)]))
                .ToList();
            return new JobSpending(job.Id, job.Stage, data.WorkItems[job.Id].Count() > 1, Totals.Sum(agents.Select(a => a.Totals)), agents);
        }

        WorkItemSpending WorkItemOf(Tracker? tracker, string? itemId, string? title, IEnumerable<Job> itsJobs)
        {
            var tickets = itsJobs
                .GroupBy(j => j.TicketUrl, StringComparer.Ordinal)
                .OrderBy(g => g.Min(j => j.CreatedAt))
                .Select(g =>
                {
                    var ticketJobs = g.OrderBy(j => j.CreatedAt).ThenBy(j => j.Id, StringComparer.Ordinal).Select(JobOf).ToList();
                    var first = g.First();
                    return new TicketSpending(first.TicketUrl, first.TicketId, first.Title, ticketJobs.Any(j => j.Shared),
                        Totals.Sum(ticketJobs.Select(j => j.Totals)), ticketJobs);
                })
                .ToList();
            return new WorkItemSpending(tracker, itemId, title, tickets.Any(t => t.Shared), Totals.Sum(tickets.Select(t => t.Totals)), tickets);
        }

        var workItems = data.WorkItems
            .SelectMany(g => g)
            .GroupBy(w => (w.Tracker, w.ItemId))
            .OrderBy(g => g.Key.Tracker).ThenBy(g => g.Key.ItemId, StringComparer.Ordinal)
            .Select(g => WorkItemOf(g.Key.Tracker, g.Key.ItemId,
                g.Select(w => w.Title).FirstOrDefault(t => t is not null),
                g.Select(w => w.JobId).Distinct(StringComparer.Ordinal).Select(id => jobs[id])))
            .ToList();

        // The jobs of a spec with no (scope) work item: grouped last, so that every run is somewhere in the tree.
        var unlinked = data.Jobs.Where(j => !data.WorkItems[j.Id].Any()).ToList();
        if (unlinked.Count > 0)
            workItems.Add(WorkItemOf(null, null, null, unlinked));

        // Every run once: a shared job is in several work items, but its runs are spent once.
        return new SpendingReport(workItems, Totals.Sum(data.Runs.Select(r => r.Totals)));
    }

    public async Task<IReadOnlyList<TrendPoint>> GetTrendAsync(TrendPeriod period, CancellationToken cancellationToken = default)
    {
        var data = await ReadAsync(cancellationToken).ConfigureAwait(false);
        return [.. data.Runs
            .GroupBy(r => PeriodStart(r.StartedAt, period))
            .OrderBy(g => g.Key)
            .Select(g => new TrendPoint(g.Key, Totals.Sum(g.Select(r => r.Totals))))];
    }

    /// <summary>The start of the UTC day, or of the ISO week (Monday), that <paramref name="time"/> is in.</summary>
    public static DateTimeOffset PeriodStart(DateTimeOffset time, TrendPeriod period)
    {
        var day = new DateTimeOffset(time.UtcDateTime.Date, TimeSpan.Zero);
        return period == TrendPeriod.Day ? day : day.AddDays(-(((int)day.DayOfWeek + 6) % 7));
    }

    private sealed record Read(IReadOnlyList<Job> Jobs, ILookup<string, JobWorkItem> WorkItems, IReadOnlyList<RunSpending> Runs,
        IReadOnlyDictionary<long, string> RunJob);

    private async Task<Read> ReadAsync(CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        var jobs = await db.Jobs.AsNoTracking().OrderBy(j => j.CreatedAt).ThenBy(j => j.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        var workItems = (await db.JobWorkItems.AsNoTracking().ToListAsync(cancellationToken).ConfigureAwait(false))
            .ToLookup(w => w.JobId, StringComparer.Ordinal);
        var runs = await db.AgentRuns.AsNoTracking().OrderBy(r => r.StartedAt).ThenBy(r => r.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);

        var costs = RunCosts.Of(runs.Select(r => new RunCosts.Run(r.Id, r.SessionId, r.TotalCostUsd, r.StartedAt)));
        var now = _clock.GetUtcNow();
        return new Read(jobs, workItems,
            [.. runs.Select(r => new RunSpending(r.Id, r.Agent, r.Round, r.Attempt, r.EndStatus, r.StartedAt, new Totals(
                costs[r.Id],
                r.InputTokens, r.OutputTokens, r.CacheCreationTokens, r.CacheReadTokens,
                // A run without result has no duration_ms: its time is the one of its row (§5: it keeps what was counted).
                r.DurationMs ?? (long)Math.Max(0, ((r.EndedAt ?? now) - r.StartedAt).TotalMilliseconds),
                r.DurationApiMs ?? 0,
                Runs: 1,
                RunsWithoutCost: costs[r.Id] is null ? 1 : 0)))],
            runs.ToDictionary(r => r.Id, r => r.JobId));
    }

    /// <summary>A duration as the page writes it: <c>1 h 02 min</c>, <c>3 min 05 s</c>, <c>12 s</c>.</summary>
    public static string Duration(long milliseconds)
    {
        var time = TimeSpan.FromMilliseconds(milliseconds);
        return time.TotalHours >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{(int)time.TotalHours} h {time.Minutes:00} min")
            : time.TotalMinutes >= 1 ? string.Create(CultureInfo.InvariantCulture, $"{time.Minutes} min {time.Seconds:00} s")
            : string.Create(CultureInfo.InvariantCulture, $"{time.Seconds} s");
    }
}
