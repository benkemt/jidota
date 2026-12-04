using System.Buffers.Text;
using System.Security.Cryptography;
using Jidota.Data;
using Microsoft.Extensions.Logging;

namespace Jidota.Hosts;

/// <summary>What <see cref="PostgresContainer.ProvisionAsync"/> did with the container.</summary>
internal enum ProvisionOutcome
{
    Created,
    Started,
    AlreadyRunning,
}

/// <summary>How long <see cref="PostgresContainer"/> waits for the database.</summary>
internal sealed record PostgresContainerOptions
{
    /// <summary>
    /// Not given by the architecture. The first start of the image initialises the database (initdb),
    /// then restarts the server: a few seconds on a laptop. 60 s leaves room for a slow disk without
    /// leaving <c>jidota init</c> hanging on a container that will never answer.
    /// </summary>
    public TimeSpan ReadyTimeout { get; init; } = TimeSpan.FromSeconds(60);

    public TimeSpan PollDelay { get; init; } = TimeSpan.FromMilliseconds(500);
}

/// <summary>
/// Creates or reuses the local PostgreSQL container of JidoTa (ARCHITECTURE.md §3, §9.1, ticket 12),
/// for <c>jidota init</c> (ticket 13):
/// <list type="bullet">
/// <item>a container that exists is started if stopped, never recreated; its volume is never removed;</item>
/// <item>the password is random, generated once, stored in <c>secrets.json</c> before the container is
/// created, and given to <c>docker</c> through its environment only; it is never logged (Invariant 11);</item>
/// <item>returns once the database accepts a connection.</item>
/// </list>
/// </summary>
internal sealed class PostgresContainer(
    IDockerHost docker,
    LocalSecrets secrets,
    IDatabaseProbe probe,
    ILogger<PostgresContainer> logger,
    PostgresContainerOptions? options = null)
{
    private readonly PostgresContainerOptions _options = options ?? new();

    public async Task<ProvisionOutcome> ProvisionAsync(PostgresContainerSpec spec, CancellationToken cancellationToken = default)
    {
        var state = await docker.InspectAsync(spec.Name, cancellationToken).ConfigureAwait(false);
        var password = secrets.ReadPostgresPassword();

        // A container that exists was created with the password of secrets.json: a new one would not
        // open it, and recreating the container is never done. Checked before touching the container.
        if (state != ContainerState.Missing && password is null)
            throw new DatabaseAccessException(
                $"The container {spec.Name} exists but secrets.json holds no PostgreSQL password: restore secrets.json, " +
                $"or remove the container and its volume {spec.Volume} yourself to start from an empty database.");

        ProvisionOutcome outcome;
        switch (state)
        {
            case ContainerState.Missing:
                if (password is null)
                {
                    password = NewPassword();
                    // Stored before docker runs: a container created with a password no file holds
                    // could never be reached again.
                    secrets.WritePostgresPassword(password);
                }
                await docker.RunPostgresAsync(spec, password, cancellationToken).ConfigureAwait(false);
                outcome = ProvisionOutcome.Created;
                break;

            case ContainerState.Stopped:
                await docker.StartAsync(spec.Name, cancellationToken).ConfigureAwait(false);
                outcome = ProvisionOutcome.Started;
                break;

            default:
                outcome = ProvisionOutcome.AlreadyRunning;
                break;
        }

        logger.LogInformation("PostgreSQL container {container}: {outcome}", spec.Name, outcome);
        await WaitUntilReadyAsync(spec, password!, cancellationToken).ConfigureAwait(false);
        return outcome;
    }

    /// <summary>The connection the container offers, as <c>config.json</c> holds it (no password).</summary>
    public static PostgresConnection ConnectionOf(PostgresContainerSpec spec) =>
        new() { Host = "127.0.0.1", Port = spec.Port, Database = spec.Database, User = spec.User };

    private async Task WaitUntilReadyAsync(PostgresContainerSpec spec, string password, CancellationToken cancellationToken)
    {
        var connection = ConnectionOf(spec);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(_options.ReadyTimeout);
        try
        {
            while (!await probe.AcceptsConnectionAsync(connection, password, timeout.Token).ConfigureAwait(false))
                await Task.Delay(_options.PollDelay, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException(
                $"PostgreSQL in container {spec.Name} did not accept a connection on 127.0.0.1:{spec.Port} " +
                $"within {_options.ReadyTimeout.TotalSeconds:0} s: see `docker logs {spec.Name}`.");
        }
    }

    // 32 random bytes, base64url: no character docker or a connection string would need to escape.
    private static string NewPassword() => Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32));
}
