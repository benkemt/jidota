using Bunit;
using Jidota.Data;
using Jidota.Recording;
using Jidota.Spec;
using Jidota.Tests.Data;
using Jidota.Web.Dashboard;
using Microsoft.Extensions.DependencyInjection;

namespace Jidota.Tests.Web;

// Ticket 34: the totals of the Spending view, on a seeded database.
[Trait("Category", "Integration")]
public sealed class SpendingQueryTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    // A Tuesday.
    private static readonly DateTimeOffset T0 = DateTimeOffset.Parse("2026-12-08T08:00:00Z");

    private static Job NewJob(string id, string ticket, int minutes) => new()
    {
        Id = id,
        TicketUrl = $"https://github.com/owner/specs/issues/{ticket}",
        TicketId = "T" + ticket,
        Title = "Ticket " + ticket,
        SpecUrl = "https://github.com/owner/specs/issues/40",
        SpecTitle = "The spec",
        CodeRepository = "https://github.com/owner/repo",
        StartBranch = "main",
        Branch = "factory/" + id,
        Worktree = "/worktrees/" + id,
        Stage = JobStage.Done,
        CreatedAt = T0.AddMinutes(minutes),
        UpdatedAt = T0.AddMinutes(minutes),
    };

    private static AgentRun Run(string jobId, string agent, Guid session, decimal? cost, DateTimeOffset start, long input,
        long? durationMs = 60_000, RunEndStatus end = RunEndStatus.Finished, DateTimeOffset? ended = null) => new()
    {
        JobId = jobId,
        Agent = agent,
        SessionId = session,
        TotalCostUsd = cost,
        InputTokens = input,
        OutputTokens = input / 10,
        CacheCreationTokens = input / 20,
        CacheReadTokens = input * 2,
        DurationMs = durationMs,
        DurationApiMs = durationMs / 2,
        StartRepository = "https://github.com/owner/repo",
        StartHead = "abc123",
        StartClean = true,
        EndStatus = end,
        StartedAt = start,
        EndedAt = ended ?? start.AddMilliseconds(durationMs ?? 0),
    };

    private static readonly Guid ResumedSession = Guid.NewGuid();

    /// <summary>
    /// ADO 100: two tickets (T1: jobs a and b; T2: job c), four agents (a: builder and security-reviewer; b: builder, resumed;
    /// c: code-reviewer, whose second run crashed). ADO 200 and ADO 300 share job d. Job e has no work item.
    /// </summary>
    private async Task<JidotaDatabase> SeededAsync()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        await database.InTransactionAsync((db, _) =>
        {
            db.Jobs.AddRange(NewJob("001-t1-a", "1", 1), NewJob("002-t1-b", "1", 2), NewJob("003-t2-c", "2", 3),
                NewJob("004-t3-d", "3", 4), NewJob("005-t4-e", "4", 5));
            return Task.CompletedTask;
        });
        await database.InTransactionAsync((db, _) =>
        {
            db.JobWorkItems.AddRange(
                new JobWorkItem { JobId = "001-t1-a", Tracker = Tracker.AzureDevOps, ItemId = "100", Title = "Export the invoices" },
                new JobWorkItem { JobId = "002-t1-b", Tracker = Tracker.AzureDevOps, ItemId = "100", Title = "Export the invoices" },
                new JobWorkItem { JobId = "003-t2-c", Tracker = Tracker.AzureDevOps, ItemId = "100", Title = "Export the invoices" },
                new JobWorkItem { JobId = "004-t3-d", Tracker = Tracker.AzureDevOps, ItemId = "200", Title = "Audit log" },
                new JobWorkItem { JobId = "004-t3-d", Tracker = Tracker.AzureDevOps, ItemId = "300", Title = "Retention" });
            db.AgentRuns.AddRange(
                Run("001-t1-a", "builder", Guid.NewGuid(), 1.00m, T0.AddMinutes(10), 1000),
                Run("001-t1-a", "security-reviewer", Guid.NewGuid(), 0.50m, T0.AddMinutes(20), 400),
                // The builder of b, then its rework (--resume): total_cost_usd 1.20 counts from the start of the session.
                Run("002-t1-b", "builder", ResumedSession, 0.70m, T0.AddMinutes(30), 800),
                Run("002-t1-b", "builder", ResumedSession, 1.20m, T0.AddMinutes(50), 300),
                Run("003-t2-c", "code-reviewer", Guid.NewGuid(), 0.30m, T0.AddMinutes(60), 200),
                // Crashed: no result, no cost, no duration_ms; 90 s between its start and its end.
                Run("003-t2-c", "code-reviewer", Guid.NewGuid(), null, T0.AddMinutes(70), 50, durationMs: null, RunEndStatus.Crashed,
                    T0.AddMinutes(70).AddSeconds(90)),
                // A week earlier.
                Run("004-t3-d", "builder", Guid.NewGuid(), 2.00m, T0.AddDays(-7), 500),
                Run("005-t4-e", "builder", Guid.NewGuid(), 0.10m, T0.AddDays(1), 100));
            return Task.CompletedTask;
        });
        return database;
    }

    private static void AssertSum(Totals expected, IEnumerable<Totals> parts) => Assert.Equal(expected, Totals.Sum(parts));

    [Fact]
    public async Task Each_level_totals_equal_the_sum_of_its_runs()
    {
        var report = await new SpendingQuery(await SeededAsync()).GetReportAsync();

        var invoices = report.WorkItems[0];
        Assert.Equal((Tracker.AzureDevOps, "100", "Export the invoices"), (invoices.Tracker!.Value, invoices.ItemId, invoices.Title));
        Assert.Equal(["T1", "T2"], invoices.Tickets.Select(t => t.TicketId));
        Assert.Equal(["001-t1-a", "002-t1-b"], invoices.Tickets[0].Jobs.Select(j => j.JobId));
        Assert.Equal(["builder", "security-reviewer"], invoices.Tickets[0].Jobs[0].Agents.Select(a => a.Agent));

        // Every level is the sum of the level below, down to the runs.
        AssertSum(invoices.Totals, invoices.Tickets.Select(t => t.Totals));
        foreach (var ticket in invoices.Tickets)
        {
            AssertSum(ticket.Totals, ticket.Jobs.Select(j => j.Totals));
            foreach (var job in ticket.Jobs)
            {
                AssertSum(job.Totals, job.Agents.Select(a => a.Totals));
                foreach (var agent in job.Agents)
                    AssertSum(agent.Totals, agent.Runs.Select(r => r.Totals));
            }
        }

        // And the values of the seeded runs: 1.00 + 0.50 + 0.70 + (1.20 - 0.70) + 0.30.
        Assert.Equal(3.00m, invoices.Totals.Cost);
        Assert.Equal(1000 + 400 + 800 + 300 + 200 + 50, invoices.Totals.InputTokens);
        Assert.Equal(100 + 40 + 80 + 30 + 20 + 5, invoices.Totals.OutputTokens);
        Assert.Equal(50 + 20 + 40 + 15 + 10 + 2, invoices.Totals.CacheCreationTokens);
        Assert.Equal(2 * (1000 + 400 + 800 + 300 + 200 + 50), invoices.Totals.CacheReadTokens);
        Assert.Equal(5 * 60_000 + 90_000, invoices.Totals.WallClockMs);
        Assert.Equal(5 * 30_000, invoices.Totals.ApiMs);
        Assert.Equal(6, invoices.Totals.Runs);
        Assert.Equal(1.50m, invoices.Tickets[0].Jobs[0].Totals.Cost);
        Assert.Equal(1.00m, invoices.Tickets[0].Jobs[0].Agents[0].Totals.Cost);
    }

    [Fact]
    public async Task A_job_linked_to_two_work_items_is_in_both_marked_shared_and_counted_once_in_the_grand_total()
    {
        var report = await new SpendingQuery(await SeededAsync()).GetReportAsync();

        var audit = report.WorkItems.Single(w => w.ItemId == "200");
        var retention = report.WorkItems.Single(w => w.ItemId == "300");
        Assert.Equal(2.00m, audit.Totals.Cost);
        Assert.Equal(2.00m, retention.Totals.Cost);
        Assert.True(audit.Shared);
        Assert.True(retention.Shared);
        Assert.True(audit.Tickets.Single().Jobs.Single().Shared);
        Assert.False(report.WorkItems.Single(w => w.ItemId == "100").Shared);

        // 3.00 + 2.00 + 0.10, not 3.00 + 2.00 + 2.00 + 0.10.
        Assert.Equal(5.10m, report.GrandTotal.Cost);
        Assert.Equal(8, report.GrandTotal.Runs);
        // The job with no work item is in the tree too, last.
        var unlinked = report.WorkItems[^1];
        Assert.Null(unlinked.Tracker);
        Assert.Equal(["005-t4-e"], unlinked.Tickets.SelectMany(t => t.Jobs).Select(j => j.JobId));
    }

    [Fact]
    public async Task A_crashed_run_adds_tokens_and_time_but_no_cost_and_is_listed_as_no_cost()
    {
        var report = await new SpendingQuery(await SeededAsync()).GetReportAsync();

        var reviewer = report.WorkItems[0].Tickets[1].Jobs.Single().Agents.Single();
        var crashed = reviewer.Runs[1];
        Assert.Equal(RunEndStatus.Crashed, crashed.EndStatus);
        Assert.Null(crashed.Totals.Cost);
        Assert.Equal(1, crashed.Totals.RunsWithoutCost);
        Assert.Equal(50, crashed.Totals.InputTokens);
        Assert.Equal(90_000, crashed.Totals.WallClockMs);
        Assert.Equal(0, crashed.Totals.ApiMs);
        Assert.Equal(0.30m, reviewer.Totals.Cost);
        Assert.Equal(250, reviewer.Totals.InputTokens);
        Assert.Equal(60_000 + 90_000, reviewer.Totals.WallClockMs);
        Assert.Equal(1, reviewer.Totals.RunsWithoutCost);
    }

    [Fact]
    public async Task A_resumed_session_counts_its_cost_from_the_previous_run_of_the_session()
    {
        var report = await new SpendingQuery(await SeededAsync()).GetReportAsync();

        var job = report.WorkItems[0].Tickets[0].Jobs[1];
        Assert.Equal("002-t1-b", job.JobId);
        Assert.Equal([0.70m, 0.50m], job.Agents.Single().Runs.Select(r => r.Totals.Cost));
        Assert.Equal(1.20m, job.Totals.Cost);
    }

    [Fact]
    public async Task The_trend_gives_the_same_totals_per_day_or_per_week()
    {
        var query = new SpendingQuery(await SeededAsync());

        var days = await query.GetTrendAsync(TrendPeriod.Day);
        var weeks = await query.GetTrendAsync(TrendPeriod.Week);

        Assert.Equal(["2026-12-01", "2026-12-08", "2026-12-09"], days.Select(d => d.Start.ToString("yyyy-MM-dd")));
        Assert.Equal([2.00m, 3.00m, 0.10m], days.Select(d => d.Totals.Cost));
        // ISO weeks from Monday: 30 November and 7 December.
        Assert.Equal(["2026-11-30", "2026-12-07"], weeks.Select(w => w.Start.ToString("yyyy-MM-dd")));
        Assert.Equal([2.00m, 3.10m], weeks.Select(w => w.Totals.Cost));
        Assert.Equal(7, weeks[1].Totals.Runs);
    }
}

/// <summary>The data of the Spending view, faked: a report the test sets, and the trend periods asked for.</summary>
internal sealed class FakeSpendingData : ISpendingData
{
    public SpendingReport Report { get; set; } = new([], Totals.Zero);

    public List<TrendPeriod> TrendsAsked { get; } = [];

    public Task<SpendingReport> GetReportAsync(CancellationToken cancellationToken = default) => Task.FromResult(Report);

    public Task<IReadOnlyList<TrendPoint>> GetTrendAsync(TrendPeriod period, CancellationToken cancellationToken = default)
    {
        TrendsAsked.Add(period);
        var start = DateTimeOffset.Parse(period == TrendPeriod.Day ? "2026-12-08T00:00:00Z" : "2026-12-07T00:00:00Z");
        return Task.FromResult<IReadOnlyList<TrendPoint>>([new TrendPoint(start, SpendingPageTests.Cost(1.25m))]);
    }
}

// Ticket 34: the Spending view rendered with bUnit against a fake spending service.
[Trait("Category", "Unit")]
public sealed class SpendingPageTests : IDisposable
{
    private readonly BunitContext _context = new();
    private readonly FakeSpendingData _data = new();

    public SpendingPageTests()
    {
        _context.Services.AddSingleton<ISpendingData>(_data);
        _data.Report = Report();
    }

    public void Dispose() => _context.Dispose();

    internal static Totals Cost(decimal? cost, int runs = 1) =>
        new(cost, 1000, 100, 50, 2000, 60_000, 30_000, runs, cost is null ? runs : 0);

    private static RunSpending Run(long id, string agent, decimal? cost) =>
        new(id, agent, 1, 1, cost is null ? RunEndStatus.Crashed : RunEndStatus.Finished, DateTimeOffset.Parse("2026-12-08T10:00:00Z"), Cost(cost));

    /// <summary>ADO 100: ticket T1, job a (builder; security-reviewer that crashed). ADO 200: job d, shared with ADO 300.</summary>
    private static SpendingReport Report()
    {
        var jobA = new JobSpending("001-t1-a", JobStage.Done, false, Cost(1.00m, 2),
        [
            new AgentSpending("builder", Cost(1.00m), [Run(1, "builder", 1.00m)]),
            new AgentSpending("security-reviewer", Cost(null), [Run(2, "security-reviewer", null)]),
        ]);
        var jobD = new JobSpending("004-t3-d", JobStage.Done, true, Cost(2.00m), [new AgentSpending("builder", Cost(2.00m), [Run(3, "builder", 2.00m)])]);
        return new SpendingReport(
        [
            new WorkItemSpending(Tracker.AzureDevOps, "100", "Export the invoices", false, Cost(1.00m, 2),
                [new TicketSpending("https://github.com/owner/specs/issues/1", "T1", "Ticket 1", false, Cost(1.00m, 2), [jobA])]),
            new WorkItemSpending(Tracker.AzureDevOps, "200", "Audit log", true, Cost(2.00m),
                [new TicketSpending("https://github.com/owner/specs/issues/3", "T3", "Ticket 3", true, Cost(2.00m), [jobD])]),
            new WorkItemSpending(Tracker.AzureDevOps, "300", "Retention", true, Cost(2.00m),
                [new TicketSpending("https://github.com/owner/specs/issues/3", "T3", "Ticket 3", true, Cost(2.00m), [jobD])]),
        ], Cost(3.00m, 3));
    }

    private IRenderedComponent<SpendingPage> Render() => _context.Render<SpendingPage>();

    private static void Expand(IRenderedComponent<SpendingPage> page, string key) => page.Find($"button.expand[data-expand='{key}']").Click();

    private static void ExpandAll(IRenderedComponent<SpendingPage> page)
    {
        Expand(page, "w:100");
        Expand(page, "w:100|t:https://github.com/owner/specs/issues/1");
        Expand(page, "w:100|t:https://github.com/owner/specs/issues/1|j:001-t1-a");
        Expand(page, "w:200");
        Expand(page, "w:200|t:https://github.com/owner/specs/issues/3");
        Expand(page, "w:200|t:https://github.com/owner/specs/issues/3|j:004-t3-d");
    }

    [Fact]
    public void The_estimate_label_is_rendered_next_to_every_cost()
    {
        var page = Render();
        ExpandAll(page);

        var costs = page.FindAll("td.cost").Where(c => c.TextContent.Contains('$')).ToList();
        Assert.NotEmpty(costs);
        Assert.All(costs, cell => Assert.Contains("(estimate)", cell.TextContent));
        Assert.Contains("an estimate, not a bill", page.Find("#estimate-note").TextContent);
    }

    [Fact]
    public void A_shared_cost_has_its_shared_marker_and_a_run_with_no_cost_shows_no_cost_not_zero()
    {
        var page = Render();
        ExpandAll(page);

        Assert.NotNull(page.Find("tr[data-key='w:200'] td.cost .shared"));
        Assert.NotNull(page.Find("tr[data-key='w:300'] td.cost .shared"));
        Assert.Empty(page.FindAll("tr[data-key='w:100'] td.cost .shared"));
        Assert.Empty(page.FindAll("tr.grand-total td.cost .shared"));

        var crashed = page.Find("tr[data-run='2'] td.cost");
        Assert.Equal("no cost", crashed.TextContent.Trim());
        Assert.DoesNotContain("$0.00", page.Markup);
    }

    [Fact]
    public void Expanding_a_work_item_shows_its_tickets_then_a_ticket_its_jobs_then_a_job_its_agents()
    {
        var page = Render();
        Assert.Equal(3, page.FindAll("tr[data-level='work-item']").Count);
        Assert.Empty(page.FindAll("tr[data-level='ticket']"));

        Expand(page, "w:100");
        Assert.Equal("T1", page.Find("tr[data-level='ticket']").TextContent.Split('—')[0].Trim(' ', '+', '−'));
        Assert.Empty(page.FindAll("tr[data-level='job']"));

        Expand(page, "w:100|t:https://github.com/owner/specs/issues/1");
        Assert.Contains("001-t1-a", page.Find("tr[data-level='job']").TextContent);
        Assert.Empty(page.FindAll("tr[data-level='agent']"));

        Expand(page, "w:100|t:https://github.com/owner/specs/issues/1|j:001-t1-a");
        Assert.Equal(["builder", "security-reviewer"], page.FindAll("tr[data-level='agent'] td:first-child").Select(c => c.TextContent.Trim()));
        Assert.Equal(2, page.FindAll("tr[data-level='run']").Count);

        Expand(page, "w:100");
        Assert.Empty(page.FindAll("tr[data-level='ticket']"));
    }

    [Fact]
    public void Switching_the_trend_from_day_to_week_asks_the_service_for_the_weekly_totals()
    {
        var page = Render();
        Assert.Equal([TrendPeriod.Day], _data.TrendsAsked);
        Assert.Equal("day", page.Find("table.trend-table").GetAttribute("data-period"));

        page.Find("#trend-week").Click();

        Assert.Equal([TrendPeriod.Day, TrendPeriod.Week], _data.TrendsAsked);
        Assert.Equal("week", page.Find("table.trend-table").GetAttribute("data-period"));
        Assert.NotNull(page.Find("tr[data-period-start='2026-12-07']"));
        Assert.Contains("$1.25 (estimate)", page.Find("table.trend-table td.cost").TextContent);
    }
}
