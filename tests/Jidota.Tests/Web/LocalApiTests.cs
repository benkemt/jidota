using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Jidota.Agents;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Poller;
using Jidota.Recording;
using Jidota.Tests.Data;
using Jidota.Tests.Poller;
using Jidota.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jidota.Tests.Web;

/// <summary>
/// The local API in a test server (WebApplicationFactory): its own services and pipeline (<see cref="LocalApi"/>), the token
/// written by its hosted service to a temporary data folder, and fakes for the jobs side.
/// </summary>
internal sealed class LocalApiFactory(JidotaPaths paths, IHumanActions actions, IInstanceControl instance) : WebApplicationFactory<ApiToken>
{
    protected override IHostBuilder CreateHostBuilder() =>
        new HostBuilder().ConfigureWebHost(web => web
            .UseContentRoot(AppContext.BaseDirectory)
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton(paths);
                services.AddSingleton(new LocalSecrets(paths));
                services.AddLocalApi();
                // The fakes win over the registrations of AddLocalApi: the last one is the one resolved.
                services.AddSingleton(actions);
                services.AddSingleton(instance);
            })
            .Configure(app => app.UseLocalApi()));
}

// Ticket 31: the local API, its routes, its token and its errors. The jobs side is faked (IHumanActions, IInstanceControl);
// the address is checked against a real Kestrel. The real InstanceControl is in InstanceControlTests.
[Trait("Category", "Integration")]
public sealed class LocalApiTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-api-").FullName;
    private readonly JidotaPaths _paths;
    private readonly IHumanActions _actions = Substitute.For<IHumanActions>();
    private readonly IInstanceControl _instance = Substitute.For<IInstanceControl>();
    private readonly List<IDisposable> _disposables = [];

    public LocalApiTests()
    {
        _paths = new JidotaPaths(_root);
        _instance.StatusAsync(Arg.Any<CancellationToken>()).Returns(Status(new PauseState(null, null, null, null)));
    }

    public void Dispose()
    {
        foreach (var disposable in Enumerable.Reverse(_disposables))
            disposable.Dispose();
        Directory.Delete(_root, recursive: true);
    }

    internal static readonly JidotaConfig Config = new()
    {
        Project = "owner/2", IssuesRepository = "owner/specs",
        Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
    };

    private LocalApiFactory NewFactory()
    {
        var factory = new LocalApiFactory(_paths, _actions, _instance);
        _disposables.Add(factory);
        return factory;
    }

    /// <summary>A client of a started API, and the token its start wrote to <c>api.token</c>.</summary>
    private (HttpClient Client, string Token) Started(LocalApiFactory? factory = null)
    {
        var client = (factory ?? NewFactory()).CreateClient();
        _disposables.Add(client);
        return (client, new LocalSecrets(_paths).ReadApiToken()!);
    }

    private static HttpRequestMessage Request(HttpMethod method, string path, string? token = null, object? body = null)
    {
        var request = new HttpRequestMessage(method, path);
        if (token is not null)
            request.Headers.Add(LocalApi.TokenHeader, token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        return request;
    }

    private static async Task<JsonElement> BodyAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();

    private static InstanceStatus Status(PauseState pause, IReadOnlyList<Job>? jobs = null, PollResult? lastPoll = null) =>
        new(pause, Stopping: false, jobs ?? [], RunningJobs: 0, ParallelJobs: 3, lastPoll);

    internal static Job NewJob(string id, JobStage stage, DateTimeOffset createdAt) => new()
    {
        Id = id,
        TicketUrl = $"https://github.com/owner/specs/issues/{id.Length}",
        TicketId = "T1",
        Title = "A ticket",
        SpecUrl = "https://github.com/owner/specs/issues/1",
        SpecTitle = "The spec",
        CodeRepository = "https://github.com/owner/repo",
        StartBranch = "main",
        Branch = $"factory/{id}",
        Worktree = $"/worktrees/{id}",
        Stage = stage,
        Round = 1,
        Reason = stage == JobStage.NeedsHuman ? "two rework rounds" : null,
        CreatedAt = createdAt,
    };

    // --- every route, the token ----------------------------------------------------------------

    /// <summary>Every route of the API, with a valid body.</summary>
    public static TheoryData<string, string> Routes => new()
    {
        { "GET", "/api/status" },
        { "POST", "/api/jobs" },
        { "POST", "/api/jobs/001-t1-a/approve" },
        { "POST", "/api/jobs/001-t1-a/rework" },
        { "POST", "/api/jobs/001-t1-a/cancel" },
        { "POST", "/api/stop" },
        { "POST", "/api/resume" },
        // An unknown path too: the token is checked before routing.
        { "GET", "/api/unknown" },
    };

    private static object? BodyOf(string path) =>
        path.EndsWith("/jobs", StringComparison.Ordinal) ? new { target = "https://github.com/owner/specs/issues/41" }
        : path.EndsWith("/rework", StringComparison.Ordinal) ? new { note = "rename the method" }
        : null;

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task Every_route_without_the_token_or_with_a_wrong_one_is_401_and_does_nothing(string method, string path)
    {
        var (client, token) = Started();

        foreach (var candidate in new string?[] { null, "wrong", token + "x", token.ToUpperInvariant() })
        {
            using var response = await client.SendAsync(Request(new HttpMethod(method), path, candidate, BodyOf(path)));

            Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            var body = await BodyAsync(response);
            Assert.Equal("unauthorized", body.GetProperty("outcome").GetString());
            Assert.DoesNotContain(token, body.GetProperty("message").GetString());
        }

        Assert.Empty(_actions.ReceivedCalls());
        Assert.Empty(_instance.ReceivedCalls());
    }

    [Fact]
    public async Task With_the_token_a_route_answers_and_an_unknown_path_is_404()
    {
        var (client, token) = Started();

        using var status = await client.SendAsync(Request(HttpMethod.Get, "/api/status", token));
        using var unknown = await client.SendAsync(Request(HttpMethod.Get, "/api/unknown", token));

        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [Fact]
    public async Task The_token_is_new_at_each_start_and_the_previous_one_no_longer_opens_anything()
    {
        var (first, firstToken) = Started();
        using (var response = await first.SendAsync(Request(HttpMethod.Get, "/api/status", firstToken)))
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var (second, secondToken) = Started();

        Assert.NotEqual(firstToken, secondToken);
        Assert.Equal(secondToken, new LocalSecrets(_paths).ReadApiToken());
        using (var old = await second.SendAsync(Request(HttpMethod.Get, "/api/status", firstToken)))
            Assert.Equal(HttpStatusCode.Unauthorized, old.StatusCode);
        using (var current = await second.SendAsync(Request(HttpMethod.Get, "/api/status", secondToken)))
            Assert.Equal(HttpStatusCode.OK, current.StatusCode);
    }

    [Fact]
    public async Task The_dashboard_url_carries_the_token_once_and_sets_a_cookie_for_the_next_calls()
    {
        var factory = NewFactory();
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = true });
        _disposables.Add(client);
        var token = new LocalSecrets(_paths).ReadApiToken()!;

        using var first = await client.GetAsync($"/api/status?{LocalApi.TokenQuery}={Uri.EscapeDataString(token)}");

        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        var cookie = Assert.Single(first.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith($"{LocalApi.TokenCookie}={token};", cookie);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);

        // No header, no query: the cookie alone.
        using var next = await client.GetAsync("/api/status");
        Assert.Equal(HttpStatusCode.OK, next.StatusCode);

        // A cookie of an earlier start is refused.
        var stale = factory.CreateClient(new WebApplicationFactoryClientOptions { HandleCookies = false });
        _disposables.Add(stale);
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/status");
        request.Headers.Add("Cookie", $"{LocalApi.TokenCookie}=stale");
        using var refused = await stale.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    // --- each route, the same code as the CLI action -------------------------------------------

    [Fact]
    public async Task Each_route_calls_its_action_with_the_values_of_the_request()
    {
        var (client, token) = Started();
        var done = new ActionResult(ActionStatus.Done, "ok");
        _actions.RunAsync(default!, default).ReturnsForAnyArgs(done);
        _actions.ApproveAsync(default!, default).ReturnsForAnyArgs(done);
        _actions.ReworkAsync(default!, default!, default).ReturnsForAnyArgs(done);
        _actions.CancelAsync(default!, default).ReturnsForAnyArgs(done);
        _instance.Stop().Returns(new ActionResult(ActionStatus.Accepted, "stopping"));
        _instance.Resume().Returns(done);

        foreach (var (method, path) in Routes.Select(r => ((string)r[0], (string)r[1])).Where(r => r.Item2 != "/api/unknown"))
        {
            using var response = await client.SendAsync(Request(new HttpMethod(method), path, token, BodyOf(path)));
            Assert.True(response.IsSuccessStatusCode, $"{method} {path}: {response.StatusCode}");
        }

        await _instance.Received(1).StatusAsync(Arg.Any<CancellationToken>());
        await _actions.Received(1).RunAsync("https://github.com/owner/specs/issues/41", Arg.Any<CancellationToken>());
        await _actions.Received(1).ApproveAsync("001-t1-a", Arg.Any<CancellationToken>());
        await _actions.Received(1).ReworkAsync("001-t1-a", "rename the method", Arg.Any<CancellationToken>());
        await _actions.Received(1).CancelAsync("001-t1-a", Arg.Any<CancellationToken>());
        _instance.Received(1).Stop();
        _instance.Received(1).Resume();
    }

    [Fact]
    public void The_instance_routes_reach_the_human_actions_and_the_instance_control_of_the_host()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        JidotaHost.ConfigureServices(services);
        services.AddSingleton(Config);
        services.AddSingleton(_paths);
        services.AddSingleton(new LocalSecrets(_paths));
        services.AddSingleton(GitHubProject.Parse(Config.Project));
        services.AddSingleton(new JidotaDatabase("Host=127.0.0.1;Port=1;Database=none;Username=none;Password=none", SecretSet.Empty));
        services.AddSingleton(GitFolders.From(_paths, Config));
        services.AddSingleton(AgentLauncherOptions.From(Config));
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        using var provider = services.BuildServiceProvider();

        // One code path: the routes resolve the singletons the poller, the runner and the stages use.
        Assert.Same(provider.GetRequiredService<HumanActions>(), provider.GetRequiredService<IHumanActions>());
        Assert.Same(provider.GetRequiredService<InstanceControl>(), provider.GetRequiredService<IInstanceControl>());
        // The token is written by a hosted service of the instance, after InstanceService (the instance lock).
        var hosted = services.Where(s => s.ServiceType == typeof(IHostedService)).Select(s => s.ImplementationType).ToList();
        Assert.True(hosted.IndexOf(typeof(InstanceService)) < hosted.IndexOf(typeof(ApiTokenService)));
    }

    // --- errors --------------------------------------------------------------------------------

    /// <summary>Each <see cref="ActionStatus"/> (by name: the type is internal), its HTTP status and its outcome.</summary>
    public static TheoryData<string, HttpStatusCode, string> Errors => new()
    {
        { nameof(ActionStatus.Done), HttpStatusCode.OK, "done" },
        { nameof(ActionStatus.Accepted), HttpStatusCode.Accepted, "accepted" },
        { nameof(ActionStatus.HumanTicket), (HttpStatusCode)422, "human-ticket" },
        { nameof(ActionStatus.Conflict), HttpStatusCode.Conflict, "conflict" },
        { nameof(ActionStatus.NotEligible), (HttpStatusCode)422, "not-eligible" },
        { nameof(ActionStatus.Busy), HttpStatusCode.Conflict, "busy" },
        { nameof(ActionStatus.NotFound), HttpStatusCode.NotFound, "not-found" },
        { nameof(ActionStatus.Failed), HttpStatusCode.InternalServerError, "failed" },
    };

    [Theory]
    [MemberData(nameof(Errors))]
    public async Task Each_case_of_an_action_has_the_status_of_the_table_and_says_which_case_it_is(string name, HttpStatusCode expected, string outcome)
    {
        var status = Enum.Parse<ActionStatus>(name);
        var (client, token) = Started();
        var result = new ActionResult(status, $"case {status}");
        _actions.RunAsync(default!, default).ReturnsForAnyArgs(result);
        _actions.ApproveAsync(default!, default).ReturnsForAnyArgs(result);
        _actions.ReworkAsync(default!, default!, default).ReturnsForAnyArgs(result);
        _actions.CancelAsync(default!, default).ReturnsForAnyArgs(result);

        foreach (var path in new[] { "/api/jobs", "/api/jobs/001-t1-a/approve", "/api/jobs/001-t1-a/rework", "/api/jobs/001-t1-a/cancel" })
        {
            using var response = await client.SendAsync(Request(HttpMethod.Post, path, token, BodyOf(path)));

            Assert.Equal(expected, response.StatusCode);
            var body = await BodyAsync(response);
            Assert.Equal(outcome, body.GetProperty("outcome").GetString());
            Assert.Equal($"case {status}", body.GetProperty("message").GetString());
        }
    }

    [Fact]
    public async Task Not_eligible_returns_the_dependencies_and_their_Status()
    {
        var (client, token) = Started();
        _actions.RunAsync(default!, default).ReturnsForAnyArgs(new ActionResult(ActionStatus.NotEligible, "dependencies not Done: T1")
        {
            Dependencies = [new DependencyStatus("T1", "https://github.com/owner/specs/issues/40", "In Progress"), new DependencyStatus("T2", "https://github.com/owner/specs/issues/39", "Done")],
        });

        using var response = await client.SendAsync(Request(HttpMethod.Post, "/api/jobs", token, new { target = "https://github.com/owner/specs/issues/41" }));

        Assert.Equal((HttpStatusCode)422, response.StatusCode);
        var dependencies = (await BodyAsync(response)).GetProperty("dependencies").EnumerateArray().ToList();
        Assert.Equal(2, dependencies.Count);
        Assert.Equal(("T1", "https://github.com/owner/specs/issues/40", "In Progress"),
            (dependencies[0].GetProperty("dependsOn").GetString(), dependencies[0].GetProperty("ticket").GetString(), dependencies[0].GetProperty("status").GetString()));
    }

    [Fact]
    public async Task An_accepted_run_returns_the_job_started_and_a_spec_the_decision_of_each_ticket()
    {
        var (client, token) = Started();
        var job = NewJob("007-t1-a-ticket", JobStage.Build, DateTimeOffset.UtcNow);
        _actions.RunAsync(default!, default).ReturnsForAnyArgs(new ActionResult(ActionStatus.Accepted, "spec: 1 of 2 tickets started")
        {
            Job = job,
            Decisions = [new SchedulerDecision.Started("https://github.com/owner/specs/issues/41", job), new SchedulerDecision.Busy("https://github.com/owner/specs/issues/42", "no free slot")],
        });

        using var response = await client.SendAsync(Request(HttpMethod.Post, "/api/jobs", token, new { target = "https://github.com/owner/specs/issues/40" }));

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal(("007-t1-a-ticket", "build"), (body.GetProperty("job").GetProperty("id").GetString(), body.GetProperty("job").GetProperty("stage").GetString()));
        var decisions = body.GetProperty("decisions").EnumerateArray().ToList();
        Assert.Equal(("started", "007-t1-a-ticket"), (decisions[0].GetProperty("decision").GetString(), decisions[0].GetProperty("jobId").GetString()));
        Assert.Equal("busy", decisions[1].GetProperty("decision").GetString());
    }

    [Theory]
    [InlineData("/api/jobs", null)]
    [InlineData("/api/jobs", "{}")]
    [InlineData("/api/jobs", """{ "target": "" }""")]
    [InlineData("/api/jobs", """{ "target": 41 }""")]
    [InlineData("/api/jobs", "not json")]
    [InlineData("/api/jobs/001-t1-a/rework", null)]
    [InlineData("/api/jobs/001-t1-a/rework", """{ "note": "   " }""")]
    [InlineData("/api/jobs/001-t1-a/rework", """["a note"]""")]
    public async Task A_body_the_route_cannot_read_is_400_failed_and_runs_nothing(string path, string? body)
    {
        var (client, token) = Started();
        var request = Request(HttpMethod.Post, path, token);
        if (body is not null)
            request.Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("failed", (await BodyAsync(response)).GetProperty("outcome").GetString());
        Assert.Empty(_actions.ReceivedCalls());
    }

    // --- status --------------------------------------------------------------------------------

    [Fact]
    public async Task Status_during_a_quota_pause_shows_paused_quota_and_the_resume_time()
    {
        var clock = new ManualClock();
        using var pause = new PauseController(Config, NullLogger<PauseController>.Instance, clock);
        var resetsAt = clock.GetUtcNow() + TimeSpan.FromMinutes(10);
        await pause.ReportAsync("001-t1-a", new AgentRunOutcome(7, Guid.NewGuid(),
            new RecordedRun(RunEndStatus.Quota, HasResult: true, IsError: false, "success", [], new RateLimit("rejected", resetsAt, null), SessionStarted: true)));
        _instance.StatusAsync(Arg.Any<CancellationToken>()).Returns(_ => Status(pause.State,
            [NewJob("001-t1-a", JobStage.Build, clock.GetUtcNow())], new PollResult(clock.GetUtcNow(), Skipped: false, TicketsSeen: 4)));
        var (client, token) = Started();

        using var response = await client.SendAsync(Request(HttpMethod.Get, "/api/status", token));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await BodyAsync(response);
        Assert.Equal("paused", body.GetProperty("state").GetString());
        Assert.Equal("quota", body.GetProperty("paused").GetString());
        Assert.Equal(resetsAt, body.GetProperty("resumesAt").GetDateTimeOffset());
        Assert.Equal("build", body.GetProperty("jobs")[0].GetProperty("stage").GetString());
        Assert.Equal(4, body.GetProperty("lastPoll").GetProperty("ticketsSeen").GetInt32());

        // The clock reaches resetsAt: running again, the pause fields written empty.
        clock.Advance(TimeSpan.FromMinutes(10));
        using var after = await client.SendAsync(Request(HttpMethod.Get, "/api/status", token));
        var running = await BodyAsync(after);
        Assert.Equal("running", running.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, running.GetProperty("paused").ValueKind);
        Assert.Equal(JsonValueKind.Null, running.GetProperty("resumesAt").ValueKind);
    }

    // --- address -------------------------------------------------------------------------------

    [Fact]
    public async Task The_instance_listens_on_127_0_0_1_only()
    {
        // The host of `serve`, with its own pipeline and a real Kestrel, on a free port; its hosted services but the token's
        // are left out (no database here), and the jobs side is faked.
        var builder = JidotaHost.CreateBuilder(new LoggingOptions { Folder = Path.Combine(_root, "logs") }, apiPort: 0);
        foreach (var hosted in builder.Services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType != typeof(ApiTokenService)).ToList())
            builder.Services.Remove(hosted);
        builder.Services.AddSingleton(_paths);
        builder.Services.AddSingleton(new LocalSecrets(_paths));
        builder.Services.AddSingleton(_actions);
        builder.Services.AddSingleton(_instance);
        await using var app = JidotaHost.Build(builder);

        await app.StartAsync();
        try
        {
            var address = Assert.Single(app.Urls);
            var uri = new Uri(address);
            Assert.Equal(IPAddress.Loopback, IPAddress.Parse(uri.Host));
            Assert.DoesNotContain("0.0.0.0", address);

            // The check of the ticket, as curl would do it: the status with the token, 401 without.
            using var client = new HttpClient { BaseAddress = uri };
            var token = new LocalSecrets(_paths).ReadApiToken()!;
            using (var withToken = await client.SendAsync(Request(HttpMethod.Get, "/api/status", token)))
                Assert.Equal(HttpStatusCode.OK, withToken.StatusCode);
            using (var without = await client.GetAsync("/api/status"))
                Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
        }
        finally
        {
            await app.StopAsync();
        }
    }
}

// Ticket 31: the status, stop and resume of the instance, as the routes reach them, against PostgreSQL (Testcontainers).
[Trait("Category", "Integration")]
public sealed class InstanceControlTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    [Fact]
    public async Task The_instance_control_reads_the_open_jobs_the_slots_the_pause_and_stops_and_resumes()
    {
        var database = new JidotaDatabase(await postgres.NewDatabaseAsync(), SecretSet.Empty);
        await database.MigrateAsync();
        var now = DateTimeOffset.UtcNow;
        await using (var db = database.CreateContext())
        {
            db.Jobs.AddRange(
                LocalApiTests.NewJob("002-t2-b", JobStage.NeedsHuman, now.AddMinutes(2)),
                LocalApiTests.NewJob("001-t1-a", JobStage.Build, now.AddMinutes(1)),
                LocalApiTests.NewJob("003-t3-c", JobStage.Review, now.AddMinutes(3)),
                LocalApiTests.NewJob("004-t4-d", JobStage.Done, now.AddMinutes(4)),
                LocalApiTests.NewJob("005-t5-e", JobStage.Cancelled, now.AddMinutes(5)));
            await db.SaveChangesAsync();
        }
        var clock = new ManualClock();
        using var pause = new PauseController(LocalApiTests.Config with { ParallelJobs = 3 }, NullLogger<PauseController>.Instance, clock);
        await pause.ReportAsync("001-t1-a", new AgentRunOutcome(7, Guid.NewGuid(),
            new RecordedRun(RunEndStatus.Auth, HasResult: true, IsError: true, "error", [], null, SessionStarted: true)));
        var lifetime = Substitute.For<IHostApplicationLifetime>();
        var signal = new StopSignal();
        // No job loop runs here: the runner's stages and the poller's poll are never reached.
        var runner = new JobRunner(null!, NullLogger<JobRunner>.Instance, signal);
        var control = new InstanceControl(pause, new DrainStop(signal, runner, lifetime, NullLogger<DrainStop>.Instance), runner,
            new PollerService(null!, LocalApiTests.Config, NullLogger<PollerService>.Instance), LocalApiTests.Config with { ParallelJobs = 3 }, database);

        var status = await control.StatusAsync();

        Assert.Equal(["001-t1-a", "002-t2-b", "003-t3-c"], status.Jobs.Select(j => j.Id));
        Assert.Equal((2, 3), (status.RunningJobs, status.ParallelJobs));
        Assert.Equal(PauseReason.Auth, status.Pause.Paused);
        Assert.False(status.Stopping);
        Assert.Null(status.LastPoll);

        // jidota resume ends the auth pause.
        Assert.Equal(ActionStatus.Done, control.Resume().Status);
        Assert.Null((await control.StatusAsync()).Pause.Paused);
        Assert.Equal("runs were not paused: nothing to resume", control.Resume().Message);

        // jidota stop: the drain starts, answered at once; with no run in progress the host is asked to stop.
        Assert.Equal(ActionStatus.Accepted, control.Stop().Status);
        Assert.True(signal.IsStopping);
        Assert.True((await control.StatusAsync()).Stopping);
        await Task.Delay(200);
        lifetime.Received(1).StopApplication();
        Assert.Equal(ActionStatus.Accepted, control.Stop().Status);
    }
}
