using System.Net;
using System.Net.Sockets;
using Jidota.Cli.Init;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Tests.Hosts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;

namespace Jidota.Tests.Cli;

// Ticket 13 with a real docker and git: fake gh, claude and az, a test container name of its own, removed
// by the test with its volume.
[Trait("Category", "Integration")]
public sealed class InitDockerTests : IAsyncLifetime
{
    private readonly string _name = "jidota-test-init-" + Guid.NewGuid().ToString("N")[..12];
    private readonly InitBed _bed = new();
    private readonly List<ProcessRequest> _docker = [];
    private InitOptions _options = null!;

    public Task InitializeAsync()
    {
        _options = new InitOptions { ContainerName = _name, VolumeName = _name + "-data", Port = FreePort() };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await Real.RunAsync(new ProcessRequest("docker", ["rm", "-f", _options.ContainerName]));
        await Real.RunAsync(new ProcessRequest("docker", ["volume", "rm", _options.VolumeName]));
        _bed.Dispose();
    }

    private static readonly ProcessRunner Real = new(NullLogger<ProcessRunner>.Instance);

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    // gh, claude and az answer from the fake; git and docker are the real ones.
    private sealed class Routing(FakeCli fake, List<ProcessRequest> docker) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            if (request.FileName is "gh" or "claude" or "az")
                return fake.RunAsync(request, cancellationToken);
            if (request.FileName == "docker")
                docker.Add(request);
            return Real.RunAsync(request, cancellationToken);
        }
    }

    private Task<int> InitAsync(string input)
    {
        var runner = new Routing(_bed.Cli, _docker);
        var container = new PostgresContainer(new DockerHost(runner), _bed.Secrets, new PostgresProbe(), new ListLogger<PostgresContainer>());
        return new Initializer(_bed.Paths, new Prerequisites(runner), _bed.GitHub, container, _bed.Secrets, new SchemaMigrator(),
            new StringReader(input), _bed.Output, _bed.Error, _bed.Log, _options).RunAsync();
    }

    [Fact]
    public async Task Init_provisions_the_container_and_creates_the_tables_and_a_second_init_changes_nothing()
    {
        Assert.Equal(0, await InitAsync("benkemt/2\nbenkemt/spec-demo\n"));
        Assert.Equal("", _bed.Error.ToString());
        Assert.DoesNotContain("MISSING", _bed.Output.ToString());

        var config = JidotaConfig.Load(_bed.Paths);
        var password = _bed.Secrets.ReadPostgresPassword()!;
        Assert.Equal(_options.Port, config.Postgres.Port);
        Assert.DoesNotContain(password, File.ReadAllText(_bed.Paths.ConfigFile));

        // The tables of ticket 11 exist, and no migration is pending.
        var database = JidotaDatabase.From(config, _bed.Secrets, Jidota.Recording.SecretSet.Empty);
        Assert.Empty(await database.PendingMigrationsAsync());
        await using (var db = database.CreateContext())
        {
            var tables = await db.Database
                .SqlQuery<string>($"SELECT table_name AS \"Value\" FROM information_schema.tables WHERE table_schema = 'public'")
                .ToListAsync();
            Assert.Superset(
                new HashSet<string> { "jobs", "job_events", "review_rounds", "agent_runs", "tool_calls", "run_lines", "pull_requests", "job_work_items" },
                tables.ToHashSet());
        }
        var id = (await Real.RunAsync(new ProcessRequest("docker", ["container", "inspect", "--format", "{{.Id}}", _options.ContainerName]))).Stdout.Trim();

        // Second init: the Project now has the two options; nothing is created or sent again.
        _bed.StatusOptionsAre(InitBed.Six);
        _bed.GitHub.ClearReceivedCalls();
        Assert.Equal(0, await InitAsync(""));

        Assert.Contains("already running", _bed.Output.ToString());
        await _bed.GitHub.DidNotReceiveWithAnyArgs().UpdateSingleSelectOptionsAsync(default!, default!, default);
        Assert.Single(_docker, r => r.Arguments[0] == "run");
        Assert.Equal(id, (await Real.RunAsync(new ProcessRequest("docker", ["container", "inspect", "--format", "{{.Id}}", _options.ContainerName]))).Stdout.Trim());
        Assert.Equal(password, _bed.Secrets.ReadPostgresPassword());
        Assert.DoesNotContain(_docker.SelectMany(r => r.Arguments), a => a.Contains(password));
    }
}
