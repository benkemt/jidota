using System.Text.Json;

namespace Jidota.Hosts;

/// <summary>The local PostgreSQL container of JidoTa: what <c>docker run</c> creates and where it listens.</summary>
internal sealed record PostgresContainerSpec
{
    /// <summary>
    /// <c>postgres:19.0</c>: the current major of the official image when <c>Hosts/Docker</c> was written
    /// (2026-12-04), pinned by tag so every install runs the same server (ARCHITECTURE.md §8.3). A new
    /// major needs a <c>pg_upgrade</c> of the volume, so the tag only changes on purpose.
    /// </summary>
    public const string DefaultImage = "postgres:19.0";

    public required string Name { get; init; }

    /// <summary>The named volume of the data; never removed (ticket 12).</summary>
    public required string Volume { get; init; }

    /// <summary>Port published on <c>127.0.0.1</c>.</summary>
    public required int Port { get; init; }

    public required string User { get; init; }

    public required string Database { get; init; }

    public string Image { get; init; } = DefaultImage;
}

/// <summary>What <c>docker container inspect</c> says of a container.</summary>
internal enum ContainerState
{
    Missing,
    Running,
    Stopped,
}

/// <summary>
/// Every <c>docker</c> call of jidota (ARCHITECTURE.md §4 <c>Hosts/Docker</c>, ticket 12), through the
/// process runner of ticket 07. Each method throws <see cref="CliFailureException"/> when <c>docker</c>
/// fails (Docker not running, image not found…), with its message. Docker is local: no retry (§7.1
/// retries the network calls of <c>gh</c>, <c>az</c> and <c>git</c>).
/// </summary>
internal interface IDockerHost
{
    /// <summary><c>docker container inspect &lt;name&gt;</c>.</summary>
    Task<ContainerState> InspectAsync(string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates and starts the PostgreSQL container, its port published on <c>127.0.0.1</c> only (§3).
    /// The password goes through the environment of the <c>docker</c> process, never its argv: the
    /// command line of a process can be read by other local users (Invariant 11).
    /// </summary>
    Task RunPostgresAsync(PostgresContainerSpec spec, string password, CancellationToken cancellationToken = default);

    /// <summary><c>docker start &lt;name&gt;</c> of a stopped container.</summary>
    Task StartAsync(string name, CancellationToken cancellationToken = default);
}

internal sealed class DockerHost(IProcessRunner runner) : IDockerHost
{
    private const string Docker = "docker";

    public async Task<ContainerState> InspectAsync(string name, CancellationToken cancellationToken = default)
    {
        var result = await runner.RunAsync(new ProcessRequest(Docker, ["container", "inspect", name]), cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            // "Error response from daemon: No such container: <name>" (Docker 29.8.1).
            if (result.Stderr.Contains("No such container", StringComparison.OrdinalIgnoreCase))
                return ContainerState.Missing;
            throw Failure(result);
        }

        var containers = JsonSerializer.Deserialize<List<InspectedContainer>>(result.Stdout, JsonOptions) ?? [];
        return containers switch
        {
            [] => ContainerState.Missing,
            [{ State.Running: true }, ..] => ContainerState.Running,
            _ => ContainerState.Stopped,
        };
    }

    public async Task RunPostgresAsync(PostgresContainerSpec spec, string password, CancellationToken cancellationToken = default)
    {
        string[] arguments =
        [
            "run", "-d",
            "--name", spec.Name,
            // 127.0.0.1 only, never all interfaces (§3).
            "-p", $"127.0.0.1:{spec.Port}:5432",
            // From 18 on the image keeps its data in /var/lib/postgresql/<major>/docker and refuses a
            // mount on /var/lib/postgresql/data: one mount on /var/lib/postgresql, where pg_upgrade expects it.
            "-v", $"{spec.Volume}:/var/lib/postgresql",
            "-e", $"POSTGRES_USER={spec.User}",
            // No value: docker takes it from its own environment, set below.
            "-e", "POSTGRES_PASSWORD",
            "-e", $"POSTGRES_DB={spec.Database}",
            spec.Image,
        ];
        var request = new ProcessRequest(Docker, arguments)
        {
            Environment = new Dictionary<string, string?> { ["POSTGRES_PASSWORD"] = password },
        };
        var result = await runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw Failure(result);
    }

    public async Task StartAsync(string name, CancellationToken cancellationToken = default)
    {
        var result = await runner.RunAsync(new ProcessRequest(Docker, ["start", name]), cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
            throw Failure(result);
    }

    private static CliFailureException Failure(ProcessResult result) =>
        new(new CliFailure(CliErrors.Classify(result) ?? CliFailureKind.Failed, CliErrors.Message(result)));

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    // The part of `docker container inspect` that is read.
    private sealed record InspectedContainer(InspectedState? State);

    private sealed record InspectedState(bool Running);
}
