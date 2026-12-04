using System.Net;
using System.Net.Sockets;
using Jidota.Data;
using Jidota.Hosts;
using Npgsql;

namespace Jidota.Tests.Hosts;

// Ticket 12. docker is never started: a fake runner answers as docker 29.8.1 does.
[Trait("Category", "Unit")]
public sealed class PostgresContainerTests : IDisposable
{
    private const string NoSuchContainer = "Error response from daemon: No such container: jidota-postgres";
    private const string Running = """[{"Id":"abc","State":{"Status":"running","Running":true}}]""";
    private const string Exited = """[{"Id":"abc","State":{"Status":"exited","Running":false}}]""";

    private static readonly PostgresContainerSpec Spec = new()
    {
        Name = "jidota-postgres", Volume = "jidota-postgres-data", Port = 5433, User = "jidota", Database = "jidota",
    };

    private readonly string _data = Directory.CreateTempSubdirectory("jidota-pg-").FullName;
    private readonly FakeCli _docker = new();
    private readonly LocalSecrets _secrets;
    private readonly FakeProbe _probe = new();
    private readonly ListLogger<PostgresContainer> _logger = new();

    public PostgresContainerTests() => _secrets = new LocalSecrets(new JidotaPaths(_data));

    public void Dispose() => Directory.Delete(_data, recursive: true);

    private PostgresContainer Container(TimeSpan? readyTimeout = null) =>
        new(new DockerHost(_docker), _secrets, _probe, _logger, new PostgresContainerOptions
        {
            ReadyTimeout = readyTimeout ?? TimeSpan.FromSeconds(5),
            PollDelay = TimeSpan.FromMilliseconds(1),
        });

    private sealed class FakeProbe : IDatabaseProbe
    {
        public int NotReadyFor { get; set; }

        public bool Never { get; set; }

        public List<(PostgresConnection Connection, string Password)> Calls { get; } = [];

        public Task<bool> AcceptsConnectionAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default)
        {
            Calls.Add((postgres, password));
            return Task.FromResult(!Never && Calls.Count > NotReadyFor);
        }
    }

    private string[][] Argvs => [.. _docker.Calls.Select(c => c.Arguments.ToArray())];

    [Fact]
    public async Task Create_publishes_on_127_0_0_1_and_passes_the_password_through_the_environment_only()
    {
        _docker.Fail("container inspect", NoSuchContainer);
        _probe.NotReadyFor = 3;

        Assert.Equal(ProvisionOutcome.Created, await Container().ProvisionAsync(Spec));

        var password = _secrets.ReadPostgresPassword();
        Assert.False(string.IsNullOrEmpty(password));
        string[][] expected =
        [
            ["container", "inspect", "jidota-postgres"],
            [
                "run", "-d", "--name", "jidota-postgres", "-p", "127.0.0.1:5433:5432",
                "-v", "jidota-postgres-data:/var/lib/postgresql",
                "-e", "POSTGRES_USER=jidota", "-e", "POSTGRES_PASSWORD", "-e", "POSTGRES_DB=jidota", "postgres:19.0",
            ],
        ];
        Assert.Equal(expected.Select(a => string.Join(" | ", a)), Argvs.Select(a => string.Join(" | ", a)));
        Assert.All(_docker.Calls, call => Assert.Equal("docker", call.FileName));
        Assert.DoesNotContain(_docker.Calls.SelectMany(c => c.Arguments), argument => argument.Contains(password!));
        Assert.Equal(password, _docker.Calls[1].Environment!["POSTGRES_PASSWORD"]);

        // Waited for the database, on 127.0.0.1 with the stored password.
        Assert.Equal(4, _probe.Calls.Count);
        Assert.All(_probe.Calls, call => Assert.Equal(("127.0.0.1", 5433, "jidota", "jidota", password), (call.Connection.Host, call.Connection.Port, call.Connection.Database, call.Connection.User, call.Password)));
        Assert.DoesNotContain(_logger.Entries, entry => entry.Message.Contains(password!));
    }

    [Fact]
    public async Task The_password_is_generated_once()
    {
        _secrets.WritePostgresPassword("kept-from-an-earlier-init");
        _docker.Fail("container inspect", NoSuchContainer);

        await Container().ProvisionAsync(Spec);

        Assert.Equal("kept-from-an-earlier-init", _secrets.ReadPostgresPassword());
        Assert.Equal("kept-from-an-earlier-init", _docker.Calls[1].Environment!["POSTGRES_PASSWORD"]);
    }

    [Fact]
    public async Task A_running_container_is_reused_with_no_docker_run()
    {
        _secrets.WritePostgresPassword("secret-password");
        _docker.Answer("container inspect", Running);

        Assert.Equal(ProvisionOutcome.AlreadyRunning, await Container().ProvisionAsync(Spec));

        Assert.Equal([["container", "inspect", "jidota-postgres"]], Argvs);
        Assert.NotEmpty(_probe.Calls);
    }

    [Fact]
    public async Task A_stopped_container_is_started_not_recreated()
    {
        _secrets.WritePostgresPassword("secret-password");
        _docker.Answer("container inspect", Exited);

        Assert.Equal(ProvisionOutcome.Started, await Container().ProvisionAsync(Spec));

        Assert.Equal([["container", "inspect", "jidota-postgres"], ["start", "jidota-postgres"]], Argvs);
        Assert.DoesNotContain(Argvs, a => a.Contains("rm") || a.Contains("volume") || a[0] == "run");
    }

    [Fact]
    public async Task An_existing_container_with_no_stored_password_is_left_untouched()
    {
        _docker.Answer("container inspect", Exited);

        var e = await Assert.ThrowsAsync<DatabaseAccessException>(() => Container().ProvisionAsync(Spec));

        Assert.Contains("secrets.json", e.Message);
        Assert.Equal([["container", "inspect", "jidota-postgres"]], Argvs);
        Assert.Null(_secrets.ReadPostgresPassword());
    }

    [Fact]
    public async Task A_database_that_never_answers_ends_in_a_timeout_naming_the_container()
    {
        _secrets.WritePostgresPassword("secret-password");
        _docker.Answer("container inspect", Running);
        _probe.Never = true;

        var e = await Assert.ThrowsAsync<TimeoutException>(() => Container(TimeSpan.FromMilliseconds(100)).ProvisionAsync(Spec));

        Assert.Contains("docker logs jidota-postgres", e.Message);
        Assert.DoesNotContain("secret-password", e.Message);
    }

    [Fact]
    public async Task Docker_not_running_is_a_failure_with_its_message()
    {
        _docker.Fail("container inspect", "error during connect: Get \"http://%2F%2F.%2Fpipe%2FdockerDesktopLinuxEngine/v1.51/containers/x/json\": open //./pipe/dockerDesktopLinuxEngine: The system cannot find the file specified.");

        var e = await Assert.ThrowsAsync<CliFailureException>(() => Container().ProvisionAsync(Spec));

        Assert.Contains("error during connect", e.Message);
        Assert.Null(_secrets.ReadPostgresPassword());
    }
}

// Ticket 12 with a real docker: a container and a volume of their own, removed by the test.
[Trait("Category", "Integration")]
public sealed class PostgresContainerDockerTests : IAsyncLifetime
{
    private readonly string _name = "jidota-test-" + Guid.NewGuid().ToString("N")[..12];
    private readonly string _data = Directory.CreateTempSubdirectory("jidota-pg-").FullName;
    private readonly ListLogger<ProcessRunner> _runnerLog = new();
    private readonly ListLogger<PostgresContainer> _log = new();
    private readonly List<ProcessRequest> _requests = [];
    private PostgresContainerSpec _spec = null!;

    public Task InitializeAsync()
    {
        _spec = new PostgresContainerSpec { Name = _name, Volume = _name + "-data", Port = FreePort(), User = "jidota", Database = "jidota" };
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        await Docker("rm", "-f", _spec.Name);
        await Docker("volume", "rm", _spec.Volume);
        Directory.Delete(_data, recursive: true);
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static async Task<string> Docker(params string[] arguments)
    {
        var result = await new ProcessRunner(Microsoft.Extensions.Logging.Abstractions.NullLogger<ProcessRunner>.Instance)
            .RunAsync(new ProcessRequest("docker", arguments));
        return result.Stdout.Trim();
    }

    private PostgresContainer Container(LocalSecrets secrets) =>
        new(new DockerHost(new Recording(new ProcessRunner(_runnerLog), _requests)), secrets, new PostgresProbe(), _log);

    private sealed class Recording(IProcessRunner inner, List<ProcessRequest> requests) : IProcessRunner
    {
        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            requests.Add(request);
            return inner.RunAsync(request, cancellationToken);
        }
    }

    private async Task<NpgsqlConnection> ConnectAsync(string password)
    {
        // Unpooled: a pooled connection opened before `docker stop` would be handed out dead after it.
        var connection = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(
            JidotaDatabase.ConnectionString(PostgresContainer.ConnectionOf(_spec), password)) { Pooling = false }.ConnectionString);
        await connection.OpenAsync();
        return connection;
    }

    [Fact]
    public async Task Provision_connect_and_provision_again_reuses_the_container_and_its_data()
    {
        var paths = new JidotaPaths(_data);
        var secrets = new LocalSecrets(paths);

        Assert.Equal(ProvisionOutcome.Created, await Container(secrets).ProvisionAsync(_spec));
        var password = secrets.ReadPostgresPassword()!;
        var id = await Docker("container", "inspect", "--format", "{{.Id}}", _spec.Name);

        // Published on 127.0.0.1 only.
        Assert.Equal($"127.0.0.1:{_spec.Port}->5432/tcp", await Docker("ps", "--filter", $"name=^{_spec.Name}$", "--format", "{{.Ports}}"));
        Assert.Equal($"127.0.0.1:{_spec.Port}", await Docker("port", _spec.Name, "5432/tcp"));
        Assert.Equal($"[{{\"HostIp\":\"127.0.0.1\",\"HostPort\":\"{_spec.Port}\"}}]",
            await Docker("container", "inspect", "--format", "{{json (index .HostConfig.PortBindings \"5432/tcp\")}}", _spec.Name));

        // Returned once the database accepts a connection: no wait needed here.
        await using (var connection = await ConnectAsync(password))
        {
            await using var create = new NpgsqlCommand("CREATE TABLE kept (value text); INSERT INTO kept VALUES ('still here')", connection);
            await create.ExecuteNonQueryAsync();
        }

        Assert.Equal(ProvisionOutcome.AlreadyRunning, await Container(secrets).ProvisionAsync(_spec));
        await Docker("stop", _spec.Name);
        Assert.Equal(ProvisionOutcome.Started, await Container(secrets).ProvisionAsync(_spec));

        // Same container, same volume, same data.
        Assert.Equal(id, await Docker("container", "inspect", "--format", "{{.Id}}", _spec.Name));
        await using (var connection = await ConnectAsync(password))
        {
            await using var read = new NpgsqlCommand("SELECT value FROM kept", connection);
            Assert.Equal("still here", await read.ExecuteScalarAsync());
        }
        Assert.Single(_requests, r => r.Arguments[0] == "run");

        // The password is in neither the argv, the logs nor config.json.
        Assert.DoesNotContain(_requests.SelectMany(r => r.Arguments), argument => argument.Contains(password));
        Assert.DoesNotContain(_runnerLog.Entries.Concat(_log.Entries), entry => entry.Message.Contains(password));
        Assert.Contains(_runnerLog.Entries, entry => entry.Message.Contains("POSTGRES_USER=jidota")); // the argv was logged
        new JidotaConfig
        {
            Project = "owner/2", IssuesRepository = "owner/specs", Postgres = PostgresContainer.ConnectionOf(_spec),
        }.Save(paths);
        Assert.DoesNotContain(password, File.ReadAllText(paths.ConfigFile));
    }
}
