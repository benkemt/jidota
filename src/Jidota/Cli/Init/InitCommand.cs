using System.CommandLine;
using Jidota.Data;
using Jidota.Hosts;
using Microsoft.Extensions.Logging;

namespace Jidota.Cli.Init;

/// <summary>
/// The <c>jidota init</c> command (§6: needs no running instance). It does not build the host of the
/// instance: its few services are created here, with the same logging (§10.1), when the command runs.
/// </summary>
internal static class InitCommand
{
    public const string Description =
        "Set JidoTa up on this machine: prerequisites, GitHub Project and issues repository, Status options, " +
        "config.json, PostgreSQL container and tables. Run it first; running it again changes nothing.";

    public static Command Create()
    {
        var command = new Command("init", Description);
        command.SetAction((parseResult, cancellationToken) =>
            RunAsync(parseResult.InvocationConfiguration.Output, parseResult.InvocationConfiguration.Error, cancellationToken));
        return command;
    }

    private static async Task<int> RunAsync(TextWriter output, TextWriter error, CancellationToken cancellationToken)
    {
        var paths = JidotaPaths.Default;
        using var loggers = JidotaLogging.CreateLoggerFactory(new LoggingOptions { Folder = paths.LogsFolder });

        var runner = new ProcessRunner(loggers.CreateLogger<ProcessRunner>());
        var retry = new CliRetry(runner, loggers.CreateLogger<CliRetry>(), new CliRetryOptions());
        var secrets = new LocalSecrets(paths);
        var container = new PostgresContainer(new DockerHost(runner), secrets, new PostgresProbe(), loggers.CreateLogger<PostgresContainer>());

        // init sends no PR body and writes no row: the GitHub host has no secret to mask.
        var initializer = new Initializer(
            paths, new Prerequisites(runner), new GitHubHost(retry, Recording.SecretSet.Empty), container, secrets, new SchemaMigrator(),
            Console.In, output, error, loggers.CreateLogger<Initializer>());
        return await initializer.RunAsync(cancellationToken).ConfigureAwait(false);
    }
}
