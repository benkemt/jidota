using System.Text.Json;
using Jidota.Data;
using Jidota.Jobs;
using Jidota.Tests.Data;
using Jidota.Tests.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Tests.EndToEnd;

// Ticket 44: the success criteria of the features (docs/features/code-factory-run-recording.md), against `serve` in the test
// process (EndToEndBed).
[Trait("Category", "Integration")]
public sealed class FeatureCriteriaTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task A_Ready_ticket_with_its_dependencies_Done_is_picked_up_within_one_poll()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var repo = bed.Repository("repo-a");
        bed.Ticket("T1", repo, status: ProjectStatus.Done);
        var ticket = bed.Ticket("T2", repo, status: ProjectStatus.Todo, dependsOn: ["T1"]);
        await bed.StartAsync();
        Assert.Empty(await bed.JobsAsync());

        bed.SetStatusByHand(ticket, ProjectStatus.Ready);
        await bed.PollAsync();

        var job = Assert.Single(await bed.JobsAsync());
        Assert.Equal(ticket.Content.Url, job.TicketUrl);
    }

    [Fact]
    public async Task The_Status_follows_its_job_until_Done_for_tickets_of_two_repositories_in_one_Project()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var gitHub = bed.Ticket("T1", bed.Repository("repo-a"));
        var azure = bed.Ticket("T2", bed.Repository("repo-b", azureDevOps: true));
        await bed.StartAsync();
        await bed.UntilStageAsync(gitHub, JobStage.Pr);
        await bed.UntilStageAsync(azure, JobStage.Pr);
        bed.MergeOpenPullRequests();
        await bed.PollAsync();
        await bed.UntilStageAsync(gitHub, JobStage.Done);
        await bed.UntilStageAsync(azure, JobStage.Done);

        string[] expected = [ProjectStatus.InProgress, ProjectStatus.InReview, ProjectStatus.Done];
        foreach (var ticket in new[] { gitHub, azure })
            Assert.Equal(expected, bed.Timeline.Events.Where(e => e.Kind == "status" && e.Subject == ticket.Content.Url).Select(e => e.Value));
        Assert.Equal([ProjectStatus.InProgress, ProjectStatus.Done],
            bed.Timeline.Events.Where(e => e.Kind == "status" && e.Subject == SchedulerBoard.SpecUrl).Select(e => e.Value));
        Assert.Equal(2, bed.PullRequests.All.Count);
        Assert.Single(bed.PullRequests.All, pr => pr.Url.StartsWith("https://dev.azure.com/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Every_job_has_a_record_of_each_of_its_runs_finished_or_not()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);

        // A rework whose builder never ends, cancelled during its run.
        var agents = EndToEndBed.Standard();
        agents["builder"] = new { hang = true };
        bed.Agents(agents);
        var job = await bed.JobAsync(ticket);
        using (var rework = await bed.PostAsync($"/api/jobs/{job.Id}/rework", new { note = "Name the file in the log line." }))
            Assert.True(rework.IsSuccessStatusCode);
        await EndToEndBed.UntilAsync(() => Task.FromResult(bed.Calls().Count == 5), "the rework builder started");
        using (var cancel = await bed.PostAsync($"/api/jobs/{job.Id}/cancel"))
            Assert.True(cancel.IsSuccessStatusCode);
        await bed.UntilStageAsync(ticket, JobStage.Cancelled);

        var runs = await bed.RunsAsync();
        var calls = bed.Calls();
        // One row per process started, whatever its end. (Matched by agent: the recorder keeps the session id of the stream,
        // and the replayed fixture holds the one of the recorded run.)
        Assert.Equal(calls.Select(c => c.Agent).Order(), runs.Select(r => r.Agent).Order());
        Assert.All(runs, r => Assert.Equal(job.Id, r.JobId));
        Assert.Equal(4, runs.Count(r => r.EndStatus == RunEndStatus.Finished));
        Assert.Equal(RunEndStatus.Cancelled, runs[^1].EndStatus);
        Assert.All(runs, r => Assert.NotNull(r.EndedAt));
    }

    [Fact]
    public async Task The_stored_totals_of_a_run_are_those_of_its_result_message()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);

        var line = File.ReadLines(Path.Combine(AppContext.BaseDirectory, EndToEndBed.Finished)).Single(l => l.Contains("\"type\":\"result\"", StringComparison.Ordinal));
        var result = JsonDocument.Parse(line).RootElement;
        var usage = result.GetProperty("usage");
        var runs = await bed.RunsAsync();
        Assert.Equal(4, runs.Count);
        Assert.All(runs, run =>
        {
            Assert.Equal(
                (usage.GetProperty("input_tokens").GetInt64(), usage.GetProperty("output_tokens").GetInt64(),
                 usage.GetProperty("cache_creation_input_tokens").GetInt64(), usage.GetProperty("cache_read_input_tokens").GetInt64()),
                (run.InputTokens, run.OutputTokens, run.CacheCreationTokens, run.CacheReadTokens));
            Assert.Equal(result.GetProperty("total_cost_usd").GetDecimal(), run.TotalCostUsd);
            Assert.Equal(result.GetProperty("num_turns").GetInt32(), run.NumTurns);
            Assert.Equal(result.GetProperty("duration_ms").GetInt64(), run.DurationMs);
            Assert.Equal(result.GetProperty("duration_api_ms").GetInt64(), run.DurationApiMs);
        });
    }

    [Fact]
    public async Task Jidota_stop_never_interrupts_a_run_and_the_job_carries_on_at_the_next_start()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var agents = EndToEndBed.Standard();
        // A builder that takes a few seconds: 15 lines, 250 ms apart.
        agents["builder"] = EndToEndBed.Builder(lineDelayMs: 250);
        bed.Agents(agents);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await EndToEndBed.UntilAsync(() => Task.FromResult(bed.Calls().Count == 1), "the builder started");

        using (var stop = await bed.PostAsync("/api/stop"))
            Assert.True(stop.IsSuccessStatusCode);
        await bed.WaitForShutdownAsync();

        var builder = Assert.Single(await bed.RunsAsync());
        Assert.Equal(RunEndStatus.Finished, builder.EndStatus);
        Assert.Equal(JobStage.Review, (await bed.JobAsync(ticket)).Stage);
        Assert.Single(bed.Calls());

        bed.Agents(EndToEndBed.Standard());
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        Assert.Equal(4, (await bed.RunsAsync()).Count);
    }

    [Fact]
    public async Task A_job_can_be_started_cancelled_and_released_through_the_API()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var repo = bed.Repository("repo-a");
        var blocked = bed.Ticket("T1", repo, status: ProjectStatus.Todo);
        var cancelled = bed.Ticket("T2", repo, status: ProjectStatus.Todo);
        var agents = EndToEndBed.Standard();
        agents["builder"] = EndToEndBed.Builder(build: "STATUS: BLOCKED\n\n# Build\n\n- Pass: 1 — Read the ticket\n- Reason: which file?\n");
        bed.Agents(agents);
        await bed.StartAsync();

        // Started: no poll runs between the human's Ready and the call.
        bed.SetStatusByHand(blocked, ProjectStatus.Ready);
        using (var run = await bed.PostAsync("/api/jobs", new { target = blocked.Content.Url }))
            Assert.True(run.IsSuccessStatusCode, await run.Content.ReadAsStringAsync());
        await bed.UntilStageAsync(blocked, JobStage.Blocked);

        // Released: a rework of the blocked job; this time the builder finishes and the job reaches its PR.
        bed.Agents(EndToEndBed.Standard());
        var job = await bed.JobAsync(blocked);
        using (var rework = await bed.PostAsync($"/api/jobs/{job.Id}/rework", new { note = "Change src/T1/." }))
            Assert.True(rework.IsSuccessStatusCode, await rework.Content.ReadAsStringAsync());
        await bed.UntilStageAsync(blocked, JobStage.Pr);
        Assert.Equal(ProjectStatus.InReview, bed.StatusOf(blocked));

        // Cancelled: during its builder's run; the ticket goes back to Todo.
        agents = EndToEndBed.Standard();
        agents["builder"] = new { hang = true };
        bed.Agents(agents);
        bed.SetStatusByHand(cancelled, ProjectStatus.Ready);
        using (var run = await bed.PostAsync("/api/jobs", new { target = cancelled.Content.Url }))
            Assert.True(run.IsSuccessStatusCode, await run.Content.ReadAsStringAsync());
        await EndToEndBed.UntilAsync(async () => (await bed.RunsAsync()).Any(r => r.EndStatus == RunEndStatus.Running), "its builder running");
        var second = await bed.JobAsync(cancelled);
        using (var cancel = await bed.PostAsync($"/api/jobs/{second.Id}/cancel"))
            Assert.True(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync());
        await bed.UntilStageAsync(cancelled, JobStage.Cancelled);
        Assert.Equal(ProjectStatus.Todo, bed.StatusOf(cancelled));
        Assert.Equal(2, (await bed.JobsAsync()).Count);
        // Only the poll at start ran, which saw both tickets at Todo: both jobs were started by the API.
        Assert.Equal(1, bed.Poller.Polls);
    }
}
