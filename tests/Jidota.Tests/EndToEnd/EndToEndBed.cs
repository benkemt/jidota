using System.Collections;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Jidota.Agents;
using Jidota.Cli;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Poller;
using Jidota.Recording;
using Jidota.Tests.Agents;
using Jidota.Tests.Data;
using Jidota.Tests.Jobs;
using Jidota.Tests.Poller;
using Jidota.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Jidota.Tests.EndToEnd;

// Ticket 44: the test bed of the invariant and edge-case suite. `serve` runs in the test process: the host of JidotaHost with
// what ServeCommand.AddConfiguration registers, on a real PostgreSQL (Testcontainers) and real git (a bare origin per code
// repository), with only the outside world replaced — GitHub and Azure DevOps in memory (one Project, its issues, the PRs),
// FakeClaude for every agent run, the CLI tokens, and an injected clock for the poller.

/// <summary>What happened outside jidota, in order: the Status writes of jidota and the merges and edits of the test's "human".</summary>
internal sealed class Timeline
{
    private readonly List<(string Kind, string Subject, string Value)> _events = [];

    public void Add(string kind, string subject, string value)
    {
        lock (_events)
            _events.Add((kind, subject, value));
    }

    public IReadOnlyList<(string Kind, string Subject, string Value)> Events
    {
        get
        {
            lock (_events)
                return [.. _events];
        }
    }
}

/// <summary>The pull requests of both hosts, in memory: only draft ones can be created, as the host interfaces allow.</summary>
internal sealed class PullRequestStore(Timeline timeline)
{
    public sealed record PullRequest(string Repository, int Number, string Base, string Head, string Subject, string Body, bool Draft,
        PullRequestState State, string? MergeCommit, string Url);

    private readonly List<PullRequest> _all = [];

    public IReadOnlyList<PullRequest> All
    {
        get
        {
            lock (_all)
                return [.. _all];
        }
    }

    /// <summary>Every description sent, at creation and at each update: what invariant 11 scans.</summary>
    public ConcurrentQueue<string> Bodies { get; } = new();

    public PullRequestRef Create(string repository, string startBranch, string branch, string subject, string body, Func<int, string> url)
    {
        Bodies.Enqueue(body);
        lock (_all)
        {
            var number = _all.Count + 1;
            _all.Add(new PullRequest(repository, number, startBranch, branch, subject, body, Draft: true, PullRequestState.Open, null, url(number)));
            return new PullRequestRef(number, url(number));
        }
    }

    public PullRequestRef? FindOpen(string repository, string branch)
    {
        lock (_all)
            return _all.LastOrDefault(p => p.Repository == repository && p.Head == branch && p.State == PullRequestState.Open) is { } pr
                ? new PullRequestRef(pr.Number, pr.Url)
                : null;
    }

    public void Update(string repository, int number, string subject, string body)
    {
        Bodies.Enqueue(body);
        Change(repository, number, pr => pr with { Subject = subject, Body = body });
    }

    public PullRequestStatus Status(string repository, int number)
    {
        lock (_all)
        {
            var pr = _all.Single(p => p.Repository == repository && p.Number == number);
            return new PullRequestStatus(pr.State, pr.MergeCommit);
        }
    }

    public void Close(string repository, int number) => Change(repository, number, pr => pr with { State = PullRequestState.Closed });

    /// <summary>The human merges the PR: done on the host, seen by jidota at its next poll.</summary>
    public void Merge(PullRequest pr, string mergeCommit)
    {
        Change(pr.Repository, pr.Number, p => p with { State = PullRequestState.Merged, MergeCommit = mergeCommit });
        timeline.Add("merge", pr.Head, mergeCommit);
    }

    private void Change(string repository, int number, Func<PullRequest, PullRequest> change)
    {
        lock (_all)
        {
            var index = _all.FindIndex(p => p.Repository == repository && p.Number == number);
            _all[index] = change(_all[index]);
        }
    }
}

/// <summary>GitHub in memory: the Project and its issues (<see cref="FakeProject"/>), and the pull requests.</summary>
internal sealed class EndToEndGitHub(FakeProject project, PullRequestStore pullRequests, Timeline timeline) : IGitHubHost
{
    public Task<string> ProjectIdAsync(GitHubProject p, CancellationToken cancellationToken = default) => project.ProjectIdAsync(p, cancellationToken);

    public Task<ProjectStatusField?> StatusFieldAsync(GitHubProject p, CancellationToken cancellationToken = default) => project.StatusFieldAsync(p, cancellationToken);

    public Task<IReadOnlyList<ProjectItem>> ItemsAsync(GitHubProject p, CancellationToken cancellationToken = default) => project.ItemsAsync(p, cancellationToken);

    public async Task WriteStatusAsync(string projectId, string itemId, string fieldId, string optionId, CancellationToken cancellationToken = default)
    {
        await project.WriteStatusAsync(projectId, itemId, fieldId, optionId, cancellationToken);
        ProjectItem item;
        lock (project.Items)
            item = project.Items.Single(i => i.Id == itemId);
        timeline.Add("status", item.Content.Url!, item.Status!);
    }

    public Task<GitHubIssue> IssueAsync(string repository, int number, CancellationToken cancellationToken = default) =>
        project.IssueAsync(repository, number, cancellationToken);

    public Task<IReadOnlyList<GitHubIssue>> SubIssuesAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        var spec = $"https://github.com/{repository}/issues/{number}";
        lock (project.Items)
            return Task.FromResult<IReadOnlyList<GitHubIssue>>([.. project.Items
                .Where(i => i.Content.Body.Contains($"parent_spec: {spec}\n", StringComparison.Ordinal))
                .Select(i => new GitHubIssue(i.Content.Number!.Value, i.Content.Title, i.Content.Body, "OPEN", i.Content.Url!))]);
    }

    public Task<PullRequestRef?> FindOpenPullRequestAsync(string repository, string branch, CancellationToken cancellationToken = default) =>
        Task.FromResult(pullRequests.FindOpen(repository, branch));

    public Task<PullRequestRef> CreateDraftPullRequestAsync(string repository, string startBranch, string branch, string subject, string body,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(pullRequests.Create(repository, startBranch, branch, subject, body, n => $"https://github.com/{repository}/pull/{n}"));

    public Task UpdatePullRequestAsync(string repository, int number, string subject, string body, CancellationToken cancellationToken = default)
    {
        pullRequests.Update(repository, number, subject, body);
        return Task.CompletedTask;
    }

    public Task<PullRequestStatus> PullRequestStatusAsync(string repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult(pullRequests.Status(repository, number));

    public Task ClosePullRequestAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        pullRequests.Close(repository, number);
        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<SingleSelectOption>> SingleSelectOptionsAsync(string fieldId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("jidota init only");

    public Task UpdateSingleSelectOptionsAsync(string fieldId, IReadOnlyList<SingleSelectOption> options, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("jidota init only");
}

/// <summary>Azure DevOps Repos in memory: the pull requests and their work item links.</summary>
internal sealed class EndToEndAzureDevOps(PullRequestStore pullRequests) : IAzureDevOpsHost
{
    public ConcurrentQueue<(int Number, IReadOnlyList<int> Ids)> Links { get; } = new();

    private static string Key(RemoteRepository repository) => $"{repository.Owner}/{repository.Project}/{repository.Name}";

    public string PullRequestUrl(RemoteRepository repository, int number) =>
        $"https://dev.azure.com/{repository.Owner}/{repository.Project}/_git/{repository.Name}/pullrequest/{number}";

    public Task<PullRequestRef?> FindOpenPullRequestAsync(RemoteRepository repository, string branch, CancellationToken cancellationToken = default) =>
        Task.FromResult(pullRequests.FindOpen(Key(repository), branch));

    public Task<PullRequestRef> CreateDraftPullRequestAsync(RemoteRepository repository, string startBranch, string branch, string subject,
        string body, string jobFolder, CancellationToken cancellationToken = default) =>
        Task.FromResult(pullRequests.Create(Key(repository), startBranch, branch, subject, body, n => PullRequestUrl(repository, n)));

    public Task UpdatePullRequestAsync(RemoteRepository repository, int number, string subject, string body, string jobFolder,
        CancellationToken cancellationToken = default)
    {
        pullRequests.Update(Key(repository), number, subject, body);
        return Task.CompletedTask;
    }

    public Task<PullRequestStatus> PullRequestStatusAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult(pullRequests.Status(Key(repository), number));

    public Task ClosePullRequestAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default)
    {
        pullRequests.Close(Key(repository), number);
        return Task.CompletedTask;
    }

    public Task LinkWorkItemsAsync(RemoteRepository repository, int number, IReadOnlyList<int> workItemIds, CancellationToken cancellationToken = default)
    {
        Links.Enqueue((number, workItemIds));
        return Task.CompletedTask;
    }
}

/// <summary>
/// Every process jidota starts, recorded, then run for real (git, FakeClaude). <see cref="FreezeWhen"/> plays the death of
/// jidota: a matching process, and every later one, is never started and never returns, as in a process that died.
/// </summary>
internal sealed class RecordingRunner(IProcessRunner inner) : IProcessRunner
{
    private readonly TaskCompletionSource _frozen = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public ConcurrentQueue<ProcessRequest> Requests { get; } = new();

    public Func<ProcessRequest, bool>? FreezeWhen { get; set; }

    public bool Frozen => _frozen.Task.IsCompleted;

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        if (!Frozen && FreezeWhen?.Invoke(request) == true)
            _frozen.TrySetResult();
        if (Frozen)
        {
            await Task.Delay(Timeout.Infinite, CancellationToken.None);
            throw new UnreachableException();
        }
        Requests.Enqueue(request);
        return await inner.RunAsync(request, cancellationToken);
    }
}

/// <summary>The tokens of <c>gh</c> and <c>az</c>: the secret the suite injects, so no real CLI is asked.</summary>
internal sealed class InjectedTokens : ICliTokens
{
    public Task<string?> GitHubTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(EndToEndBed.Secret);

    public Task<IReadOnlyList<string>> AzureTokensAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<string>>([]);
}

/// <summary>One FakeClaude call, as it recorded itself (ticket 16), with its agent_runs row as it started (Invariant 3).</summary>
internal sealed record FakeClaudeCall(string[] Args, string WorkingDirectory, int ProcessId, string? RunRow)
{
    public string Task => Args[Array.IndexOf(Args, "-p") + 1];

    public string Agent => Path.GetFileNameWithoutExtension(Args[Array.IndexOf(Args, "--append-system-prompt-file") + 1])["system-".Length..];
}

internal sealed class EndToEndBed : IAsyncDisposable
{
    /// <summary>The secret the suite injects: the <c>gh</c> token, also written by the agents in their output and files.</summary>
    public const string Secret = "ghp_E2eInjectedSecretValue0123456789abcd";

    public const string Finished = "Fixtures/stream-json/finished.jsonl";

    private readonly string _connectionString;
    private WebApplication? _app;

    public string Root { get; }
    public JidotaPaths Paths { get; }
    public JidotaConfig Config { get; }
    public JidotaDatabase Database { get; }
    public FakeProject Project { get; } = new();
    public Timeline Timeline { get; } = new();
    public PullRequestStore PullRequests { get; }
    public EndToEndAzureDevOps Azure { get; }
    public ManualClock Clock { get; } = new();
    public RecordingRunner Runner { get; private set; } = null!;
    public string ScenarioFile { get; }

    private EndToEndBed(string root, string connectionString)
    {
        Root = root;
        _connectionString = connectionString;
        Paths = new JidotaPaths(Path.Combine(root, "data"));
        ScenarioFile = Path.Combine(root, "scenario.json");
        PullRequests = new PullRequestStore(Timeline);
        Azure = new EndToEndAzureDevOps(PullRequests);

        // The data folder of `jidota init`: config.json and secrets.json for the test database.
        var connection = new NpgsqlConnectionStringBuilder(connectionString);
        Config = new JidotaConfig
        {
            Project = "owner/2",
            IssuesRepository = "owner/specs",
            ClonesFolder = Paths.DefaultClonesFolder,
            Postgres = new PostgresConnection { Host = connection.Host!, Port = connection.Port, Database = connection.Database!, User = connection.Username! },
        };
        Config.Save(Paths);
        new LocalSecrets(Paths).WritePostgresPassword(connection.Password!);
        Database = new JidotaDatabase(connectionString, SecretSet.Empty);
        Project.Items.Add(SchedulerBoard.Spec());
        Agents(Standard());
    }

    public static async Task<EndToEndBed> CreateAsync(PostgresFixture postgres)
    {
        var bed = new EndToEndBed(Directory.CreateTempSubdirectory("jidota-e2e-").FullName, await postgres.NewDatabaseAsync());
        await bed.Database.MigrateAsync();
        return bed;
    }

    // --- code repositories and tickets ------------------------------------------------------------

    /// <summary>A bare origin with one commit on main: <c>github.com/owner/&lt;name&gt;.git</c>, or an Azure DevOps remote.</summary>
    public string Repository(string name, bool azureDevOps = false) => azureDevOps
        ? TestOrigin.Create(Root, name, under: "dev.azure.com/org/proj/_git", extension: "")
        : TestOrigin.Create(Root, name);

    /// <summary>Ticket T&lt;n&gt; (issue 50 + n) of the spec, in the Project.</summary>
    public ProjectItem Ticket(string id, string codeRepo, string? status = ProjectStatus.Ready, string[]? touches = null, string[]? dependsOn = null)
    {
        var item = SchedulerBoard.Ticket(id, status, codeRepo, touches ?? [$"src/{id}/"], dependsOn);
        lock (Project.Items)
            Project.Items.Add(item);
        return item;
    }

    /// <summary>The human sets a Status by hand on the board.</summary>
    public void SetStatusByHand(ProjectItem ticket, string status)
    {
        lock (Project.Items)
        {
            var index = Project.Items.FindIndex(i => i.Id == ticket.Id);
            Project.Items[index] = Project.Items[index] with { Status = status };
        }
        Timeline.Add("hand", ticket.Content.Url!, status);
    }

    public string? StatusOf(ProjectItem ticket) => Project.StatusOf(ticket.Content.Url!);

    // --- agents -----------------------------------------------------------------------------------

    public static object Agent(string file, string content, bool commit = false, string stdout = Finished, int lineDelayMs = 0) => new
    {
        stdout,
        lineDelayMs,
        writeFiles = new[] { new { path = file, content } },
        commit,
        exitCode = 0,
    };

    public static object Builder(string stdout = Finished, int lineDelayMs = 0, string build = "STATUS: DONE\n\n# Build\n") =>
        Agent("{jobFolder}/build.md", build, commit: true, stdout, lineDelayMs);

    public static object Reviewer(string reviewer, string verdict = "PASS", string stdout = Finished) =>
        Agent("{roundFolder}/review-" + reviewer + ".md", $"VERDICT: {verdict}\n\n# Review\n", stdout: stdout);

    public static object Approver(string decision = "APPROVE", string stdout = Finished) =>
        Agent("{jobFolder}/decision.md", decision + "\n\n- Every Done when line has its proof.\n", stdout: stdout);

    /// <summary>Every agent finishes its work: build DONE, both reviews PASS, APPROVE; whichever job calls it.</summary>
    public static Dictionary<string, object> Standard(string stdout = Finished) => new()
    {
        ["builder"] = Builder(stdout),
        ["security-reviewer"] = Reviewer("security", stdout: stdout),
        ["code-reviewer"] = Reviewer("code", stdout: stdout),
        ["approver"] = Approver(stdout: stdout),
    };

    /// <summary>The scenario of each agent, by agent name (FakeClaude, ticket 44).</summary>
    public void Agents(Dictionary<string, object> byAgent) =>
        File.WriteAllText(ScenarioFile, JsonSerializer.Serialize(new { agents = byAgent }));

    /// <summary>A copy of a stream-json fixture with <paramref name="change"/> applied to its lines, in the bed's folder.</summary>
    public string Fixture(string name, Func<string[], string[]> change)
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, Finished));
        var path = Path.Combine(Root, name);
        File.WriteAllLines(path, change(lines));
        return path;
    }

    public List<FakeClaudeCall> Calls()
    {
        try
        {
            return JsonSerializer.Deserialize<List<FakeClaudeCall>>(File.ReadAllText(ScenarioFile + ".argv.json"),
                new JsonSerializerOptions(JsonSerializerDefaults.Web)) ?? [];
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return []; // not written yet, or being written
        }
    }

    // --- the instance -----------------------------------------------------------------------------

    public IServiceProvider Services => _app!.Services;

    public HttpClient Http { get; private set; } = null!;

    /// <summary>`serve`, in the test process: the host of JidotaHost, the services of AddConfiguration, the outside faked.</summary>
    public async Task StartAsync(Func<ProcessRequest, bool>? freezeWhen = null)
    {
        Runner = new RecordingRunner(new ProcessRunner(Microsoft.Extensions.Logging.Abstractions.NullLogger<ProcessRunner>.Instance)) { FreezeWhen = freezeWhen };
        var gitHub = new EndToEndGitHub(Project, PullRequests, Timeline);
        var builder = JidotaHost.CreateBuilder(new LoggingOptions { Folder = Paths.LogsFolder }, apiPort: 0);
        var services = builder.Services;
        ServeCommand.AddConfiguration(services, Paths, Config);
        // The outside world. A later registration wins over the one of JidotaHost.
        services.AddSingleton<IProcessRunner>(Runner);
        services.AddSingleton<IGitHubHost>(gitHub);
        services.AddSingleton<IAzureDevOpsHost>(Azure);
        services.AddSingleton<ICliTokens>(new InjectedTokens());
        services.AddSingleton(new SecretMaskerOptions
        {
            Environment = () => new Hashtable(),
            UserProfile = Path.Combine(Root, "profile"),
            Postgres = Config.Postgres,
        });
        services.AddSingleton(new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(10) });
        services.AddSingleton(new AgentLauncherOptions
        {
            ClaudeExecutable = FakeClaudeTests.Executable,
            RunDuration = TimeSpan.FromSeconds(60),
            // No Claude account and no network, as in the FakeClaude tests; the database for Invariant 3.
            Environment = new Dictionary<string, string?>
            {
                ["FAKE_CLAUDE_SCENARIO"] = ScenarioFile,
                ["FAKE_CLAUDE_DATABASE"] = _connectionString,
                ["CLAUDE_CODE_OAUTH_TOKEN"] = null,
                ["ANTHROPIC_API_KEY"] = null,
                ["HTTP_PROXY"] = "http://127.0.0.1:9",
                ["HTTPS_PROXY"] = "http://127.0.0.1:9",
            },
        });
        // The poller on the injected clock: a poll at start, then one each time the test moves the clock by the interval.
        services.AddSingleton(provider => new PollerService(provider.GetRequiredService<ProjectPoller>(), Config,
            provider.GetRequiredService<ILogger<PollerService>>(), Clock));

        _app = JidotaHost.Build(builder);
        // As `serve` does: the secret set before the first row, then the lock, the recovery, the token and the API.
        await _app.Services.GetRequiredService<IRefreshingSecretMasker>().RefreshAsync();
        await _app.StartAsync();
        var token = new LocalSecrets(Paths).ReadApiToken()!;
        Http = new HttpClient { BaseAddress = new Uri(_app.Urls.Single()) };
        Http.DefaultRequestHeaders.Add(LocalApi.TokenHeader, token);
        await UntilAsync(() => Task.FromResult(Poller.Polls >= 1), "first poll done");
    }

    public PollerService Poller => Services.GetRequiredService<PollerService>();

    /// <summary>One poll interval later: the next poll, waited for.</summary>
    public async Task PollAsync()
    {
        var before = Poller.Polls;
        Clock.Advance(TimeSpan.FromMinutes(Config.PollIntervalMinutes));
        await UntilAsync(() => Task.FromResult(Poller.Polls > before), "next poll done");
    }

    /// <summary>The instance stops as after `jidota stop` or a shutdown.</summary>
    public async Task StopAsync()
    {
        if (_app is null)
            return;
        Http.Dispose();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await _app.StopAsync(timeout.Token);
        }
        catch (Exception e) when (e is ObjectDisposedException or OperationCanceledException)
        {
        }
        await _app.DisposeAsync();
        _app = null;
    }

    /// <summary>Waits for the host to stop by itself (the drain stop of `jidota stop`).</summary>
    public async Task WaitForShutdownAsync()
    {
        await _app!.WaitForShutdownAsync().WaitAsync(TimeSpan.FromSeconds(60));
        await _app.DisposeAsync();
        _app = null;
    }

    public Task<HttpResponseMessage> PostAsync(string path, object? body = null) =>
        body is null ? Http.PostAsync(path, null) : Http.PostAsJsonAsync(path, body);

    // --- reading the state ------------------------------------------------------------------------

    public async Task<List<Job>> JobsAsync()
    {
        await using var db = Database.CreateContext();
        return await db.Jobs.AsNoTracking().OrderBy(j => j.Id).ToListAsync();
    }

    public async Task<Job> JobAsync(ProjectItem ticket) =>
        (await JobsAsync()).Last(j => j.TicketUrl == ticket.Content.Url);

    public async Task<List<AgentRun>> RunsAsync()
    {
        await using var db = Database.CreateContext();
        return await db.AgentRuns.AsNoTracking().OrderBy(r => r.Id).ToListAsync();
    }

    public async Task<List<JobEvent>> EventsAsync()
    {
        await using var db = Database.CreateContext();
        return await db.JobEvents.AsNoTracking().OrderBy(e => e.Id).ToListAsync();
    }

    public static async Task UntilAsync(Func<Task<bool>> condition, string what, int seconds = 90)
    {
        var watch = Stopwatch.StartNew();
        while (!await condition())
        {
            if (watch.Elapsed > TimeSpan.FromSeconds(seconds))
                throw new TimeoutException($"Still not {what} after {seconds} s.");
            await Task.Delay(50);
        }
    }

    public Task UntilStageAsync(ProjectItem ticket, JobStage stage) =>
        UntilAsync(async () => (await JobsAsync()).Any(j => j.TicketUrl == ticket.Content.Url && j.Stage == stage) &&
                               !Services.GetRequiredService<JobRunner>().IsActive((await JobAsync(ticket)).Id), $"{ticket.Content.Title} at {stage}");

    /// <summary>The human merges every open PR: its merge commit is the tip of the job branch on the bare origin.</summary>
    public void MergeOpenPullRequests()
    {
        foreach (var pr in PullRequests.All.Where(p => p.State == PullRequestState.Open))
        {
            var job = Directory.EnumerateDirectories(Path.Combine(Root, "remote"), "*", SearchOption.AllDirectories)
                .First(folder => File.Exists(Path.Combine(folder, "HEAD")) && Git(folder, "rev-parse", "--verify", "--quiet", pr.Head) is { Length: > 0 });
            PullRequests.Merge(pr, Git(job, "rev-parse", pr.Head));
        }
    }

    /// <summary>The bare origins of the bed.</summary>
    public IEnumerable<string> Origins() => Directory.EnumerateDirectories(Path.Combine(Root, "remote"), "*", SearchOption.AllDirectories)
        .Where(folder => File.Exists(Path.Combine(folder, "HEAD")) && Directory.Exists(Path.Combine(folder, "refs")));

    public static string Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEnd();
        process.StandardError.ReadToEnd();
        process.WaitForExit();
        return output.Trim();
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        foreach (var call in Calls())
        {
            try
            {
                using var process = Process.GetProcessById(call.ProcessId);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(10_000);
            }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException)
            {
                // Already gone.
            }
        }
        NpgsqlConnection.ClearAllPools();
        foreach (var file in Directory.EnumerateFiles(Root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        try
        {
            Directory.Delete(Root, recursive: true);
        }
        catch (IOException)
        {
            // A log file still held by the closing logger: the temp folder is cleaned later.
        }
    }
}
