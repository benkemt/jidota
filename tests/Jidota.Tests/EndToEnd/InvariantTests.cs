using System.Diagnostics;
using System.Reflection;
using System.Text.Json.Nodes;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Tests.Agents;
using Jidota.Tests.BranchToPr;
using Jidota.Tests.Jobs;
using CliRunner = Jidota.Tests.Cli.Cli;
using Jidota.Tests.Data;
using Jidota.Tests.Spec;
using Jidota.Tests.WorkItems;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Jidota.Tests.EndToEnd;

// Ticket 44: one test per invariant of ARCHITECTURE.md §12, against `serve` in the test process (EndToEndBed): a change that
// breaks an invariant fails its test.
[Trait("Category", "Integration")]
public sealed class InvariantTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private static bool IsClaude(ProcessRequest request) => request.FileName == FakeClaudeTests.Executable;

    private static string? AgentOf(ProcessRequest request)
    {
        var at = request.Arguments.ToList().IndexOf("--append-system-prompt-file");
        return at < 0 ? null : Path.GetFileNameWithoutExtension(request.Arguments[at + 1])["system-".Length..];
    }

    /// <summary>T1 to its draft PR, then a human rework from pr back to pr: a build, a resumed build, two review rounds.</summary>
    private static async Task<ProjectItem> ToPrWithReworkAsync(EndToEndBed bed, string note = "Name the file in the log line.")
    {
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        var job = await bed.JobAsync(ticket);
        using (var rework = await bed.PostAsync($"/api/jobs/{job.Id}/rework", new { note }))
            Assert.True(rework.IsSuccessStatusCode, await rework.Content.ReadAsStringAsync());
        await EndToEndBed.UntilAsync(async () => (await bed.EventsAsync()).Count(e => e.JobId == job.Id && e.ToStage == JobStage.Pr) == 2,
            "back at pr after the rework");
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        return ticket;
    }

    [Fact]
    public async Task Invariant_01_only_jidota_writes_the_Status_of_an_open_job_and_Done_only_after_the_PR_is_merged()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        var url = ticket.Content.Url!;

        // A human moves the open job's ticket, even to Done: put back at the next poll, the job goes on.
        foreach (var byHand in new[] { ProjectStatus.Todo, ProjectStatus.Done })
        {
            bed.SetStatusByHand(ticket, byHand);
            await bed.PollAsync();
            Assert.Equal(ProjectStatus.InReview, bed.StatusOf(ticket));
            Assert.Equal(JobStage.Pr, (await bed.JobAsync(ticket)).Stage);
        }

        bed.MergeOpenPullRequests();
        await bed.PollAsync();
        await bed.UntilStageAsync(ticket, JobStage.Done);
        Assert.Equal(ProjectStatus.Done, bed.StatusOf(ticket));

        var events = bed.Timeline.Events;
        var merged = events.ToList().FindIndex(e => e.Kind == "merge");
        var doneWrites = events.Select((e, i) => (e, i)).Where(x => x.e is ("status", var u, ProjectStatus.Done) && u == url).ToList();
        Assert.True(merged >= 0, "no merge");
        Assert.True(Assert.Single(doneWrites).i > merged, "Done was written before the PR was merged");
        // Each Status set by hand is followed by jidota's own write of the job's Status.
        foreach (var (hand, i) in events.Select((e, i) => (e, i)).Where(x => x.e.Kind == "hand"))
            Assert.Contains(events.Skip(i + 1), e => e is ("status", var u, ProjectStatus.InReview) && u == url);
    }

    [Fact]
    public async Task Invariant_02_only_job_branches_are_pushed_never_with_force_and_every_PR_is_a_draft()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var gitHub = bed.Ticket("T1", bed.Repository("repo-a"));
        var azure = bed.Ticket("T2", bed.Repository("repo-b", azureDevOps: true));
        await bed.StartAsync();
        await bed.UntilStageAsync(gitHub, JobStage.Pr);
        await bed.UntilStageAsync(azure, JobStage.Pr);
        var first = await bed.JobAsync(gitHub);
        var originA = bed.Origins().Single(o => o.Contains("repo-a"));
        var firstTip = EndToEndBed.Git(originA, "rev-parse", first.Branch);

        // A second push of the same branch, after a rework: it must be a fast-forward.
        using (var rework = await bed.PostAsync($"/api/jobs/{first.Id}/rework", new { note = "Name the file in the log line." }))
            Assert.True(rework.IsSuccessStatusCode);
        await EndToEndBed.UntilAsync(async () => (await bed.EventsAsync()).Count(e => e.JobId == first.Id && e.ToStage == JobStage.Pr) == 2, "pr again");
        await bed.UntilStageAsync(gitHub, JobStage.Pr);
        bed.MergeOpenPullRequests();
        await bed.PollAsync();
        await bed.UntilStageAsync(gitHub, JobStage.Done);
        await bed.UntilStageAsync(azure, JobStage.Done);

        var jobs = await bed.JobsAsync();
        foreach (var origin in bed.Origins())
        {
            var branches = EndToEndBed.Git(origin, "for-each-ref", "--format=%(refname:short)", "refs/heads").Split('\n').Order();
            var expected = jobs.Where(j => origin.Replace('\\', '/').EndsWith(j.CodeRepository.Split("/remote/")[1], StringComparison.Ordinal))
                .Select(j => j.Branch).Append("main").Order();
            Assert.Equal(expected, branches);
        }
        Assert.Equal(0, GitExit(originA, "merge-base", "--is-ancestor", firstTip, first.Branch));

        string[] force = ["--force", "-f", "--force-with-lease", "--force-if-includes", "--mirror", "--delete", "-d", "--all", "--tags"];
        var pushes = bed.Runner.Requests.Where(r => r.FileName == "git" && r.Arguments.Contains("push")).ToList();
        Assert.Equal(3, pushes.Count);
        Assert.All(pushes, push =>
        {
            Assert.DoesNotContain(push.Arguments, a => force.Contains(a) || a.StartsWith("--force", StringComparison.Ordinal) || a.StartsWith('+') || a.StartsWith(':'));
            Assert.Contains(push.Arguments[^1], jobs.Select(j => j.Branch));
        });

        await using var db = bed.Database.CreateContext();
        Assert.Equal(2, bed.PullRequests.All.Count);
        Assert.All(bed.PullRequests.All, pr => Assert.True(pr.Draft));
        Assert.Equal(bed.PullRequests.All.Count, await db.PullRequests.CountAsync());
    }

    private static int GitExit(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return process.ExitCode;
    }

    [Fact]
    public async Task Invariant_03_every_agent_finds_its_running_agent_runs_row_as_it_starts()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        await ToPrWithReworkAsync(bed);

        var calls = bed.Calls();
        Assert.True(calls.Count >= 8, $"{calls.Count} calls");
        Assert.Contains(calls, c => c.Args.Contains("--resume"));
        Assert.All(calls, c => Assert.Equal("running", c.RunRow));
    }

    [Fact]
    public async Task Invariant_04_killed_between_a_transition_commit_and_the_next_run_the_stored_stage_is_the_committed_one()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));

        // jidota dies as the reviewers are about to start: build → review is committed, nothing of the review ran.
        await bed.StartAsync(freezeWhen: r => IsClaude(r) && AgentOf(r) is "security-reviewer" or "code-reviewer");
        await EndToEndBed.UntilAsync(() => Task.FromResult(bed.Runner.Frozen), "frozen at the reviewers");
        await bed.StopAsync();

        var job = await bed.JobAsync(ticket);
        Assert.Equal((JobStage.Review, 1), (job.Stage, job.Round));
        Assert.Equal(JobStage.Review, (await bed.EventsAsync()).Last(e => e.JobId == job.Id && e.ToStage is not null).ToStage);
        Assert.Equal(["builder"], bed.Calls().Select(c => c.Agent));

        // The next start carries on from the committed stage.
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        // The build is not run again; the review starts over (the rows the dead instance wrote end crashed).
        Assert.Equal(["approver", "builder", "code-reviewer", "security-reviewer"], bed.Calls().Select(c => c.Agent).Order());
    }

    [Fact]
    public async Task Invariant_05_no_agent_task_holds_a_line_of_the_ticket_the_spec_or_a_review()
    {
        const string note = "Rename the helper so the log line names the file it read.";
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = await ToPrWithReworkAsync(bed, note);
        var spec = bed.Project.Items.Single(i => i.Content.Url == SchedulerBoard.SpecUrl);

        var lines = ticket.Content.Body.Split('\n').Concat(spec.Content.Body.Split('\n')).Append(note)
            .Select(l => l.Trim()).Where(l => l.Length > 0).Distinct().ToList();
        var tasks = bed.Calls().Select(c => c.Task).ToList();
        Assert.True(tasks.Count >= 8);
        Assert.All(tasks, task => Assert.DoesNotContain(lines, line => task.Contains(line, StringComparison.Ordinal)));
        // The review the builder works from was there, as a file the task points to.
        Assert.Contains(tasks, t => t.Contains("Round folder:", StringComparison.Ordinal) && t.Contains("rework", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invariant_06_a_builder_whose_reply_says_DONE_but_whose_build_md_says_BLOCKED_goes_to_blocked()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var saysDone = bed.Fixture("says-done.jsonl", lines => [.. lines.Select(line =>
        {
            if (!line.Contains("\"type\":\"result\"", StringComparison.Ordinal))
                return line;
            var result = JsonNode.Parse(line)!;
            result["result"] = "STATUS: DONE\n\nEverything is built and every test passes.";
            return result.ToJsonString();
        })]);
        var agents = EndToEndBed.Standard();
        agents["builder"] = EndToEndBed.Builder(stdout: saysDone,
            build: "STATUS: BLOCKED\n\n# Build\n\n- Pass: 1 — Read the ticket\n- Reason: the ticket names no file to change\n");
        bed.Agents(agents);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));

        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Blocked);

        var job = await bed.JobAsync(ticket);
        Assert.Contains("the ticket names no file to change", job.Reason);
        Assert.Equal(["builder"], bed.Calls().Select(c => c.Agent));
        // The reply did say DONE: it is in the recorded result line.
        Assert.Contains("STATUS: DONE", await LinesOfAsync(bed));
        Assert.Equal(ProjectStatus.NeedsHuman, bed.StatusOf(ticket));
    }

    private static async Task<string> LinesOfAsync(EndToEndBed bed)
    {
        await using var db = bed.Database.CreateContext();
        return string.Join('\n', await db.RunLines.AsNoTracking().OrderBy(l => l.RunId).ThenBy(l => l.Order).Select(l => l.Line).ToListAsync());
    }

    /// <summary>finished.jsonl with the injected secret in the result of the git status tool call (line 13).</summary>
    private static string WithSecret(EndToEndBed bed) => bed.Fixture("with-secret.jsonl", lines =>
    {
        lines[12] = lines[12].Replace("On branch", $"GITHUB_TOKEN={EndToEndBed.Secret} On branch", StringComparison.Ordinal);
        Assert.Contains(EndToEndBed.Secret, lines[12]);
        return lines;
    });

    [Fact]
    public async Task Invariant_07_a_secret_in_an_agent_output_is_masked_in_run_lines_and_tool_calls()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        bed.Agents(EndToEndBed.Standard(stdout: WithSecret(bed)));
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);

        await using var db = bed.Database.CreateContext();
        var lines = await db.RunLines.AsNoTracking().Select(l => l.Line).ToListAsync();
        var calls = await db.ToolCalls.AsNoTracking().ToListAsync();
        Assert.Equal(4, lines.Count(l => l.Contains("GITHUB_TOKEN=*** On branch", StringComparison.Ordinal)));
        Assert.DoesNotContain(lines, l => l.Contains(EndToEndBed.Secret, StringComparison.Ordinal));
        Assert.Equal(4, calls.Count(c => (c.Result ?? "").Contains("GITHUB_TOKEN=***", StringComparison.Ordinal)));
        Assert.DoesNotContain(calls, c => (c.Result ?? "").Contains(EndToEndBed.Secret, StringComparison.Ordinal) || c.Input.Contains(EndToEndBed.Secret, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invariant_08_ten_Ready_tickets_with_overlapping_touches_never_run_two_open_together_nor_more_than_3()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var repo = bed.Repository("repo-a");
        // T1 and T2 touch src/p1/, T3 and T4 src/p2/… five pairs that overlap within the pair only.
        var tickets = Enumerable.Range(1, 10).Select(n => bed.Ticket($"T{n}", repo, touches: [$"src/p{(n + 1) / 2}/"])).ToList();

        await bed.StartAsync();
        for (var turn = 0; turn < 20; turn++)
        {
            await EndToEndBed.UntilAsync(async () => (await bed.JobsAsync()).All(j => j.Stage is JobStage.Pr or JobStage.Done) &&
                                                     (await bed.JobsAsync()).All(j => !bed.Services.GetRequiredService<JobRunner>().IsActive(j.Id)), "quiet");
            if ((await bed.JobsAsync()).Count(j => j.Stage == JobStage.Done) == 10)
                break;
            bed.MergeOpenPullRequests();
            await bed.PollAsync();
        }
        var jobs = await bed.JobsAsync();
        Assert.Equal(10, jobs.Count(j => j.Stage == JobStage.Done));

        // Replayed from the job events, in the order they were committed: every state the board went through.
        var touches = jobs.ToDictionary(j => j.Id, j => j.Touches);
        var stage = new Dictionary<string, JobStage>();
        var maxRunning = 0;
        foreach (var e in (await bed.EventsAsync()).Where(e => e.ToStage is not null))
        {
            stage[e.JobId] = e.ToStage!.Value;
            var running = stage.Count(s => s.Value is JobStage.Created or JobStage.Build or JobStage.Review or JobStage.Rework or JobStage.Approve);
            Assert.True(running <= 3, $"{running} running jobs after event {e.Id}");
            maxRunning = Math.Max(maxRunning, running);
            var open = stage.Where(s => s.Value is not (JobStage.Done or JobStage.Cancelled)).Select(s => s.Key).ToList();
            foreach (var a in open)
                foreach (var b in open.Where(b => string.CompareOrdinal(a, b) < 0))
                    Assert.False(touches[a].Intersect(touches[b]).Any(), $"{a} and {b} open together after event {e.Id}");
        }
        Assert.Equal(3, maxRunning);
    }

    [Fact]
    public async Task Invariant_09_every_command_runs_in_a_clone_or_worktree_under_the_jidota_folder()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = await ToPrWithReworkAsync(bed);
        bed.MergeOpenPullRequests();
        await bed.PollAsync();
        await bed.UntilStageAsync(ticket, JobStage.Done);

        var root = Path.GetFullPath(bed.Paths.Root) + Path.DirectorySeparatorChar;
        Assert.NotEmpty(bed.Runner.Requests);
        Assert.All(bed.Runner.Requests, r => Assert.StartsWith(root, Path.GetFullPath(r.WorkingDirectory ?? "(none)") + Path.DirectorySeparatorChar));
        Assert.All(bed.Calls(), c => Assert.StartsWith(root, Path.GetFullPath(c.WorkingDirectory) + Path.DirectorySeparatorChar));
        Assert.Contains(bed.Runner.Requests, r => r.WorkingDirectory!.StartsWith(Path.GetFullPath(bed.Paths.DefaultClonesFolder), StringComparison.Ordinal));
        Assert.Contains(bed.Runner.Requests, r => r.WorkingDirectory!.StartsWith(Path.GetFullPath(bed.Paths.WorktreesFolder), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Invariant_10_cancel_and_clean_keep_a_worktree_with_uncommitted_changes()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        var job = await bed.JobAsync(ticket);
        var notes = Path.Combine(job.Worktree, "notes.txt");
        File.WriteAllText(notes, "not committed\n");

        using (var cancel = await bed.PostAsync($"/api/jobs/{job.Id}/cancel"))
            Assert.True(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync());
        await bed.UntilStageAsync(ticket, JobStage.Cancelled);
        Assert.True(File.Exists(notes));

        await bed.StopAsync();
        var clean = CliRunner.Run(bed.Paths, "clean");
        Assert.Equal(0, clean.Exit);
        Assert.True(File.Exists(notes), clean.Output + clean.Error);
        Assert.Contains(job.Id, clean.Output + clean.Error);
    }

    [Fact]
    public async Task Invariant_11_no_injected_secret_in_the_database_the_logs_the_PR_bodies_or_the_dashboard()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        var secretLine = $"- Proof: GITHUB_TOKEN={EndToEndBed.Secret} was read from the environment\n";
        var stdout = WithSecret(bed);
        bed.Agents(new Dictionary<string, object>
        {
            ["builder"] = EndToEndBed.Builder(stdout, build: "STATUS: DONE\n\n# Build\n\n" + secretLine),
            ["security-reviewer"] = EndToEndBed.Agent("{roundFolder}/review-security.md", "VERDICT: PASS\n\n# Review\n\n" + secretLine, stdout: stdout),
            ["code-reviewer"] = EndToEndBed.Agent("{roundFolder}/review-code.md", "VERDICT: PASS\n\n# Review\n\n" + secretLine, stdout: stdout),
            ["approver"] = EndToEndBed.Agent("{jobFolder}/decision.md", "APPROVE\n\n" + secretLine, stdout: stdout),
        });
        var ticket = bed.Ticket("T1", bed.Repository("repo-a"));
        await bed.StartAsync();
        await bed.UntilStageAsync(ticket, JobStage.Pr);
        bed.MergeOpenPullRequests();
        await bed.PollAsync();
        await bed.UntilStageAsync(ticket, JobStage.Done);

        // The dashboard: every page, each run's replay.
        var pages = new List<string>();
        foreach (var path in new[] { "/", "/spending", "/runs" }.Concat((await bed.RunsAsync()).Select(r => $"/runs/{r.Id}")))
        {
            using var page = await bed.Http.GetAsync(path);
            Assert.True(page.IsSuccessStatusCode, path);
            pages.Add(await page.Content.ReadAsStringAsync());
        }
        await bed.StopAsync();

        var database = await DumpAsync(bed);
        var logs = Directory.EnumerateFiles(bed.Paths.LogsFolder, "*", SearchOption.AllDirectories).Select(ReadShared).ToList();
        Assert.Contains("***", database);
        Assert.NotEmpty(logs);
        Assert.NotEmpty(bed.PullRequests.Bodies);

        Assert.DoesNotContain(EndToEndBed.Secret, database);
        Assert.All(logs, log => Assert.DoesNotContain(EndToEndBed.Secret, log));
        Assert.All(bed.PullRequests.Bodies, body => Assert.DoesNotContain(EndToEndBed.Secret, body));
        Assert.All(pages, html => Assert.DoesNotContain(EndToEndBed.Secret, html));
    }

    private static string ReadShared(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return new StreamReader(stream).ReadToEnd();
    }

    /// <summary>Every row of every table, as JSON text.</summary>
    private static async Task<string> DumpAsync(EndToEndBed bed)
    {
        await using var db = bed.Database.CreateContext();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await connection.OpenAsync();
        var tables = new List<string>();
        await using (var list = new NpgsqlCommand("SELECT table_name FROM information_schema.tables WHERE table_schema = 'public'", connection))
        await using (var reader = await list.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        Assert.Contains("run_lines", tables);
        var rows = new List<string>();
        foreach (var table in tables)
        {
            await using var dump = new NpgsqlCommand($"SELECT row_to_json(t)::text FROM \"{table}\" t", connection);
            await using var reader = await dump.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                rows.Add(reader.GetString(0));
        }
        return string.Join('\n', rows);
    }

    [Fact]
    public void Invariant_12_the_parity_golden_files_of_tickets_36_to_41_each_have_their_test()
    {
        // The parity tests run in this same suite: a missing one fails here, a failing one fails the run.
        var parity = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity");
        var tests = new (int Ticket, Type Class, string Method, string Golden)[]
        {
            (36, typeof(SpecFetchTests), nameof(SpecFetchTests.Same_arguments_give_the_source_md_stdout_stderr_and_exit_code_of_the_script), "fetch/golden"),
            (37, typeof(SpecGraphTests), nameof(SpecGraphTests.Same_arguments_give_the_output_and_exit_code_of_the_script), "graph/golden"),
            (38, typeof(SpecPublishTests), nameof(SpecPublishTests.Same_folder_gives_the_calls_files_stdout_stderr_and_exit_code_of_the_script), "publish/golden"),
            (39, typeof(BranchToPrTests), nameof(BranchToPrTests.Collect_gives_the_json_context_and_copies_of_the_script), "branch-to-pr/golden"),
            (40, typeof(WorkItemsParityTests), nameof(WorkItemsParityTests.Target_gives_the_json_calls_and_target_json_of_the_script), "workitems/golden/target"),
            (40, typeof(WorkItemsParityTests), nameof(WorkItemsParityTests.Check_gives_the_json_calls_and_proposal_of_the_script), "workitems/golden/check"),
            (41, typeof(WorkItemsCreateTests), nameof(WorkItemsCreateTests.Create_gives_the_json_calls_and_files_of_the_script), "workitems/golden/create"),
        };
        foreach (var (ticket, type, method, golden) in tests)
        {
            var test = type.GetMethod(method)!;
            Assert.True(test.GetCustomAttribute<FactAttribute>() is not null, $"ticket {ticket}: {type.Name}.{method} is not a test");
            Assert.NotEmpty(Directory.EnumerateFileSystemEntries(Path.Combine(parity, golden)));
        }
    }

    [Fact]
    public async Task Invariant_13_every_agent_run_has_the_three_isolation_flags_and_never_skips_permissions()
    {
        await using var bed = await EndToEndBed.CreateAsync(postgres);
        await ToPrWithReworkAsync(bed);

        var argvs = bed.Calls().Select(c => c.Args).ToList();
        Assert.True(argvs.Count >= 8);
        Assert.Equal(argvs.Count, bed.Runner.Requests.Count(IsClaude));
        Assert.All(argvs, argv =>
        {
            var at = Array.IndexOf(argv, "--permission-prompts");
            Assert.Equal("none", argv[at + 1]);
            at = Array.IndexOf(argv, "--setting-sources");
            Assert.Equal("user", argv[at + 1]);
            Assert.Contains("--strict-mcp-config", argv);
            Assert.DoesNotContain(argv, a => a.StartsWith("--dangerously-skip-permissions", StringComparison.Ordinal) ||
                                             a.StartsWith("--allow-dangerously-skip-permissions", StringComparison.Ordinal));
        });
    }
}
