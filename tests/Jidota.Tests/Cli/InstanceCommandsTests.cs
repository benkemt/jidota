using System.CommandLine;
using System.Net;
using System.Net.Sockets;
using Jidota.Agents;
using Jidota.Cli;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Poller;
using Jidota.Tests.Poller;
using Jidota.Tests.Web;
using Jidota.Web;
using Jidota.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jidota.Tests.Cli;

/// <summary>A command line run in-process against a data folder: its exit code, stdout and stderr.</summary>
internal sealed record CommandRun(int Exit, string Output, string Error);

internal static class Cli
{
    public static CommandRun Run(JidotaPaths paths, params string[] arguments)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var exit = JidotaCommand.Create(() => paths).Parse(arguments).Invoke(new InvocationConfiguration { Output = output, Error = error });
        return new CommandRun(exit, output.ToString(), error.ToString());
    }

    /// <summary>A port nothing listens on, for a while.</summary>
    public static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

// Ticket 32: the exit code of each answer, and the commands that need an instance when none runs.
[Trait("Category", "Unit")]
public sealed class ExitCodeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-cli-").FullName;
    private readonly JidotaPaths _paths;

    public ExitCodeTests()
    {
        _paths = new JidotaPaths(_root);
        (LocalApiTests.Config with { ApiPort = Cli.FreePort() }).Save(_paths);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Theory]
    [InlineData("done", 0)]
    [InlineData("accepted", 0)]
    [InlineData("human-ticket", 2)]
    [InlineData("conflict", 3)]
    [InlineData("not-eligible", 4)]
    [InlineData("busy", 5)]
    [InlineData("not-found", 1)]
    [InlineData("failed", 1)]
    [InlineData("unauthorized", 1)]
    [InlineData("an-outcome-of-a-later-version", 1)]
    [InlineData(null, 1)]
    public void Each_API_response_maps_to_its_exit_code(string? outcome, int exit) =>
        Assert.Equal(exit, ExitCodes.Of(outcome));

    [Fact]
    public void Every_case_of_an_action_has_an_outcome_the_CLI_maps_to_the_exit_code_of_the_table()
    {
        // The one table of §6: the CLI reads the outcome the API writes, and exits with the code of its ActionStatus.
        foreach (var status in Enum.GetValues<ActionStatus>())
            Assert.Equal(new ActionResult(status, "").ExitCode, ExitCodes.Of(LocalApi.Outcome(status)));
    }

    public static TheoryData<string[]> NeedAnInstance => new()
    {
        new[] { "stop" },
        new[] { "resume" },
        new[] { "run", "https://github.com/owner/specs/issues/41" },
        new[] { "approve", "001-t1-a" },
        new[] { "rework", "001-t1-a", "rename the method" },
        new[] { "cancel", "001-t1-a" },
    };

    [Theory]
    [MemberData(nameof(NeedAnInstance))]
    public void A_command_that_needs_an_instance_exits_6_with_the_message_when_none_was_ever_started(string[] command)
    {
        var run = Cli.Run(_paths, command);

        Assert.Equal(6, run.Exit);
        Assert.Contains("jidota is not running", run.Error);
        Assert.Contains("jidota start", run.Error);
        Assert.Equal("", run.Output);
    }

    [Theory]
    [MemberData(nameof(NeedAnInstance))]
    public void A_command_that_needs_an_instance_exits_6_with_the_message_when_the_instance_has_stopped(string[] command)
    {
        // The token of an earlier start is still there; nothing listens on the port any more.
        new LocalSecrets(_paths).WriteNewApiToken();

        var run = Cli.Run(_paths, command);

        Assert.Equal(6, run.Exit);
        Assert.Contains("jidota is not running (nothing listens on http://127.0.0.1:", run.Error);
    }

    [Fact]
    public void Status_needs_no_instance_it_says_jidota_is_not_running_and_exits_0()
    {
        Assert.Equal(new CommandRun(0, "jidota: not running (start it with `jidota start`)" + Environment.NewLine, ""), Cli.Run(_paths, "status"));
        new LocalSecrets(_paths).WriteNewApiToken();
        Assert.Equal(0, Cli.Run(_paths, "status").Exit);
    }

    [Fact]
    public void No_configuration_exits_1_and_says_to_run_init()
    {
        File.Delete(_paths.ConfigFile);

        foreach (var command in new[] { "start", "stop", "status", "clean" })
        {
            var run = Cli.Run(_paths, command);
            Assert.Equal(1, run.Exit);
            Assert.Contains("run `jidota init` first", run.Error);
        }
    }

    [Fact]
    public void The_help_lists_the_commands_and_hides_serve()
    {
        var help = Cli.Run(_paths, "--help");

        Assert.Equal(0, help.Exit);
        foreach (var command in new[] { "init", "start", "stop", "status", "resume", "run", "approve", "rework", "cancel", "clean" })
            Assert.Contains($"  {command} ", help.Output);
        Assert.DoesNotContain("  serve ", help.Output);
        // Hidden from the help, still a command: jidota start runs it.
        Assert.NotNull(JidotaCommand.Create().Subcommands.SingleOrDefault(c => c.Name == ServeCommand.Name && c.Hidden));
    }
}

// Ticket 32: each command against a running local API (a real Kestrel on 127.0.0.1, the jobs side faked): what it sends,
// what it writes, how it exits.
[Trait("Category", "Integration")]
public sealed class InstanceCommandsTests : IAsyncLifetime
{
    private const string Ticket = "https://github.com/owner/specs/issues/41";
    private const string JobId = "001-t1-a";

    private readonly string _root = Directory.CreateTempSubdirectory("jidota-cli-").FullName;
    private readonly JidotaPaths _paths;
    private readonly IHumanActions _actions = Substitute.For<IHumanActions>();
    private readonly IInstanceControl _instance = Substitute.For<IInstanceControl>();
    private WebApplication _app = null!;

    public InstanceCommandsTests() => _paths = new JidotaPaths(_root);

    public async Task InitializeAsync()
    {
        // The host of `serve`, its hosted services but the token's left out (no database here), the jobs side faked.
        var builder = JidotaHost.CreateBuilder(new LoggingOptions { Folder = Path.Combine(_root, "logs") }, apiPort: 0);
        foreach (var hosted in builder.Services.Where(s => s.ServiceType == typeof(IHostedService) && s.ImplementationType != typeof(ApiTokenService)).ToList())
            builder.Services.Remove(hosted);
        builder.Services.AddSingleton(_paths);
        builder.Services.AddSingleton(new LocalSecrets(_paths));
        builder.Services.AddSingleton(_actions);
        builder.Services.AddSingleton(_instance);
        // The dashboard (ticket 33) over a fake board: no database here.
        builder.Services.AddSingleton<IJobsDashboardData>(new FakeDashboardData());
        builder.Services.AddSingleton(LocalApiTests.Config);
        _app = JidotaHost.Build(builder);
        await _app.StartAsync();
        (LocalApiTests.Config with { ApiPort = new Uri(_app.Urls.Single()).Port }).Save(_paths);
    }

    public async Task DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private CommandRun Run(params string[] arguments) => Cli.Run(_paths, arguments);

    private void Answer(ActionResult result)
    {
        _actions.RunAsync(default!, default).ReturnsForAnyArgs(result);
        _actions.ApproveAsync(default!, default).ReturnsForAnyArgs(result);
        _actions.ReworkAsync(default!, default!, default).ReturnsForAnyArgs(result);
        _actions.CancelAsync(default!, default).ReturnsForAnyArgs(result);
        _instance.Stop().Returns(result);
        _instance.Resume().Returns(result);
    }

    [Fact]
    public async Task Each_job_command_calls_its_route_with_its_arguments()
    {
        Answer(new ActionResult(ActionStatus.Done, "ok"));

        Assert.Equal(0, Run("run", Ticket).Exit);
        Assert.Equal(0, Run("approve", JobId).Exit);
        Assert.Equal(0, Run("rework", JobId, "rename the method, keep the tests").Exit);
        Assert.Equal(0, Run("cancel", JobId).Exit);
        Assert.Equal(0, Run("stop").Exit);
        Assert.Equal(0, Run("resume").Exit);

        await _actions.Received(1).RunAsync(Ticket, Arg.Any<CancellationToken>());
        await _actions.Received(1).ApproveAsync(JobId, Arg.Any<CancellationToken>());
        await _actions.Received(1).ReworkAsync(JobId, "rename the method, keep the tests", Arg.Any<CancellationToken>());
        await _actions.Received(1).CancelAsync(JobId, Arg.Any<CancellationToken>());
        _instance.Received(1).Stop();
        _instance.Received(1).Resume();
    }

    /// <summary>Each <see cref="ActionStatus"/> (by name: the type is internal) and the exit code of §6.</summary>
    public static TheoryData<string, int> Exits => new()
    {
        { nameof(ActionStatus.Done), 0 },
        { nameof(ActionStatus.Accepted), 0 },
        { nameof(ActionStatus.HumanTicket), 2 },
        { nameof(ActionStatus.Conflict), 3 },
        { nameof(ActionStatus.NotEligible), 4 },
        { nameof(ActionStatus.Busy), 5 },
        { nameof(ActionStatus.NotFound), 1 },
        { nameof(ActionStatus.Failed), 1 },
    };

    [Theory]
    [MemberData(nameof(Exits))]
    public void Each_answer_exits_with_its_code_ok_on_stdout_otherwise_on_stderr(string name, int exit)
    {
        var status = Enum.Parse<ActionStatus>(name);
        Answer(new ActionResult(status, $"case {status}"));

        foreach (var command in new[] { new[] { "run", Ticket }, ["approve", JobId], ["rework", JobId, "a note"], ["cancel", JobId], ["stop"], ["resume"] })
        {
            var run = Run(command);

            Assert.Equal(exit, run.Exit);
            var (shown, silent) = exit == 0 ? (run.Output, run.Error) : (run.Error, run.Output);
            Assert.Equal($"case {status}" + Environment.NewLine, shown);
            Assert.Equal("", silent);
        }
    }

    [Fact]
    public void A_refused_run_lists_the_dependencies_a_spec_the_decision_for_each_ticket_a_cancel_what_it_kept()
    {
        _actions.RunAsync(Ticket, Arg.Any<CancellationToken>()).Returns(new ActionResult(ActionStatus.NotEligible, "dependencies not Done: T1")
        {
            Dependencies = [new DependencyStatus("T1", "https://github.com/owner/specs/issues/40", "In Progress"), new DependencyStatus("T2", "https://github.com/owner/specs/issues/39", null)],
        });
        var run = Run("run", Ticket);
        Assert.Equal(4, run.Exit);
        Assert.Equal(string.Join(Environment.NewLine, "dependencies not Done: T1", "  T1: In Progress (https://github.com/owner/specs/issues/40)",
            "  T2: no Status (https://github.com/owner/specs/issues/39)", ""), run.Error);

        var job = LocalApiTests.NewJob("007-t1-a-ticket", JobStage.Build, DateTimeOffset.UtcNow);
        _actions.RunAsync("https://github.com/owner/specs/issues/40", Arg.Any<CancellationToken>()).Returns(new ActionResult(ActionStatus.Accepted, "spec: 1 of 2 tickets started")
        {
            Job = job,
            Decisions = [new SchedulerDecision.Started(Ticket, job), new SchedulerDecision.Busy("https://github.com/owner/specs/issues/42", "no free slot")],
        });
        var spec = Run("run", "https://github.com/owner/specs/issues/40");
        Assert.Equal(0, spec.Exit);
        Assert.Equal(string.Join(Environment.NewLine, "spec: 1 of 2 tickets started", $"  {Ticket}: started, job 007-t1-a-ticket",
            "  https://github.com/owner/specs/issues/42: busy", ""), spec.Output);

        _actions.CancelAsync(JobId, Arg.Any<CancellationToken>()).Returns(new ActionResult(ActionStatus.Done, "job cancelled")
        {
            Kept = ["worktree /w/001-t1-a kept: contains modified or untracked files"],
        });
        Assert.Contains("  kept: worktree /w/001-t1-a kept: contains modified or untracked files", Run("cancel", JobId).Output);
    }

    [Fact]
    public void A_wrong_token_exits_1_with_the_message_on_stderr()
    {
        // Another start wrote another token: the instance refuses the one now in api.token.
        new LocalSecrets(_paths).WriteNewApiToken();

        var run = Run("approve", JobId);

        Assert.Equal(1, run.Exit);
        Assert.Contains("wrong API token", run.Error);
        Assert.Equal(1, Run("status").Exit);
        Assert.Empty(_actions.ReceivedCalls());
    }

    [Fact]
    public void Status_shows_running_paused_the_running_jobs_the_free_slots_the_last_poll_and_the_dashboard_URL_with_the_token()
    {
        var clock = new ManualClock();
        var resumesAt = clock.GetUtcNow() + TimeSpan.FromMinutes(30);
        var lastPoll = clock.GetUtcNow() - TimeSpan.FromMinutes(2);
        _instance.StatusAsync(Arg.Any<CancellationToken>()).Returns(new InstanceStatus(
            new PauseState(PauseReason.Quota, resumesAt, null, null),
            Stopping: false,
            [LocalApiTests.NewJob("001-t1-a", JobStage.Review, clock.GetUtcNow()), LocalApiTests.NewJob("002-t2-b", JobStage.NeedsHuman, clock.GetUtcNow())],
            RunningJobs: 1, ParallelJobs: 3,
            new PollResult(lastPoll, Skipped: false, TicketsSeen: 4, JobsStarted: 1)));

        var run = Run("status");

        Assert.Equal(0, run.Exit);
        var token = new LocalSecrets(_paths).ReadApiToken()!;
        var port = new Uri(_app.Urls.Single()).Port;
        string Local(DateTimeOffset t) => t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(string.Join(Environment.NewLine,
            "jidota: running",
            $"paused: quota, resumes on its own at {Local(resumesAt)}",
            "running jobs: 1 / 3, free slots: 2",
            "  001-t1-a  review  round 1  A ticket",
            $"last poll: {Local(lastPoll)}, 4 ticket(s) seen, 1 job(s) started",
            $"dashboard: http://127.0.0.1:{port}/?token={token}",
            ""), run.Output);
    }

    [Fact]
    public async Task The_dashboard_URL_of_status_opens_the_instance_and_sets_the_token_cookie()
    {
        _instance.StatusAsync(Arg.Any<CancellationToken>()).Returns(new InstanceStatus(new PauseState(null, null, null, null), false, [], 0, 3, null));
        var url = Run("status").Output.Split(Environment.NewLine).Single(l => l.StartsWith("dashboard: ", StringComparison.Ordinal))["dashboard: ".Length..];

        using var http = new HttpClient(new HttpClientHandler { UseCookies = false });
        using var response = await http.GetAsync(url);

        // The token is accepted, the Jobs view answers (ticket 33), and the cookie is set.
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(response.Headers.GetValues("Set-Cookie"), c => c.StartsWith($"{LocalApi.TokenCookie}=", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_instance_serves_the_script_of_the_live_dashboard_behind_the_token()
    {
        var token = new LocalSecrets(_paths).ReadApiToken()!;
        using var http = new HttpClient(new HttpClientHandler { UseCookies = false }) { BaseAddress = new Uri(_app.Urls.Single()) };

        using var page = new HttpRequestMessage(HttpMethod.Get, "/");
        page.Headers.Add("Cookie", $"{LocalApi.TokenCookie}={token}");
        using var html = await http.SendAsync(page);
        using var script = new HttpRequestMessage(HttpMethod.Get, "/_framework/blazor.web.js");
        script.Headers.Add("Cookie", $"{LocalApi.TokenCookie}={token}");
        using var js = await http.SendAsync(script);
        using var without = await http.GetAsync("/_framework/blazor.web.js");

        // Ticket 33: the page loads Blazor's script, which opens the SignalR circuit the live updates come through.
        Assert.Contains("_framework/blazor.web.js", await html.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, js.StatusCode);
        Assert.Equal("text/javascript", js.Content.Headers.ContentType?.MediaType);
        Assert.NotEmpty(await js.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Unauthorized, without.StatusCode);
    }

    [Fact]
    public void Start_refuses_when_an_instance_already_answers_and_starts_nothing()
    {
        _instance.StatusAsync(Arg.Any<CancellationToken>()).Returns(new InstanceStatus(new PauseState(null, null, null, null), false, [], 0, 3, null));

        var run = Run("start");
        Assert.True(run.Exit == 1 && run.Error.Contains("jidota is already running on http://127.0.0.1:"), run.ToString());

        // An instance of another start, which refuses the token in api.token, is a running jidota all the same.
        new LocalSecrets(_paths).WriteNewApiToken();
        run = Run("start");
        Assert.True(run.Exit == 1 && run.Error.Contains("jidota is already running on http://127.0.0.1:"), run.ToString());
    }

    [Fact]
    public async Task Start_refuses_a_port_another_program_holds()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var stop = new CancellationTokenSource();
        // Not an HTTP server: it accepts each connection and closes it, as a program of another protocol would.
        var accepting = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var client = await listener.AcceptTcpClientAsync(stop.Token);
            }
        });
        try
        {
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            (LocalApiTests.Config with { ApiPort = port }).Save(_paths);

            var run = Run("start");

            Assert.Equal(1, run.Exit);
            Assert.Contains($"http://127.0.0.1:{port}/", run.Error);
        }
        finally
        {
            stop.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => accepting);
            listener.Stop();
        }
    }
}

// Ticket 32: what `serve` registers from config.json completes the host of the instance.
[Trait("Category", "Unit")]
public sealed class ServeCommandTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-serve-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void Every_service_of_the_instance_resolves_with_what_serve_registers()
    {
        var paths = new JidotaPaths(_root);
        new LocalSecrets(paths).WritePostgresPassword("pg-password-0123456789");
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(Substitute.For<IHostApplicationLifetime>());
        // What the web host gives the dashboard's services (ticket 33): its configuration and its environment.
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        var environment = Substitute.For<IWebHostEnvironment>();
        environment.WebRootFileProvider.Returns(new NullFileProvider());
        services.AddSingleton(environment);
        services.AddSingleton<IHostEnvironment>(environment);
        JidotaHost.ConfigureServices(services);

        ServeCommand.AddConfiguration(services, paths, LocalApiTests.Config);

        using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true });
        var hosted = provider.GetServices<IHostedService>().Select(s => s.GetType()).ToList();
        // The data protection of the dashboard (ticket 33) between them: its keys are in memory (DashboardSetup).
        Assert.Equal([typeof(InstanceService), typeof(ApiTokenService), typeof(PollerService)],
            hosted.Where(type => type.Namespace?.StartsWith("Jidota", StringComparison.Ordinal) == true));
        Assert.NotNull(provider.GetRequiredService<IJobsDashboardData>());
        Assert.NotNull(provider.GetRequiredService<ILocalApiClient>());
        Assert.NotNull(provider.GetRequiredService<IHumanActions>());
        Assert.NotNull(provider.GetRequiredService<IInstanceControl>());
        Assert.NotNull(provider.GetRequiredService<AgentLauncher>());
        Assert.Equal(new GitHubProject("owner", 2), provider.GetRequiredService<GitHubProject>());
        Assert.NotNull(provider.GetRequiredService<JidotaDatabase>());
    }
}
