using System.CommandLine;
using Jidota.Agents;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jidota.Cli;

/// <summary>
/// The internal <c>serve</c> command (ARCHITECTURE.md §6 Commands; ticket 32): the running instance, started detached by
/// <c>jidota start</c>. Hidden from the help: no one types it. It leaves the terminal (<see cref="Detach"/>), loads
/// <c>config.json</c>, builds the host of <see cref="JidotaHost"/> with what the configuration gives, builds the secret set
/// (ticket 14), then runs until <c>jidota stop</c> has drained it (ticket 30).
/// <para>
/// A start that fails — no configuration, another instance holding the lock, a database behind its migrations, the port
/// taken — is logged and written on stderr, where <c>jidota start</c> reads it, and exits 1.
/// </para>
/// </summary>
internal static class ServeCommand
{
    public const string Name = "serve";

    public static Command Create(Func<JidotaPaths> paths)
    {
        var command = new Command(Name, "Internal: the running instance, started in the background by `jidota start`.") { Hidden = true };
        command.SetAction((parseResult, cancellationToken) => RunAsync(paths(), parseResult.InvocationConfiguration.Error, cancellationToken));
        return command;
    }

    private static async Task<int> RunAsync(JidotaPaths paths, TextWriter error, CancellationToken cancellationToken)
    {
        // First: until it is done, a terminal closed while the instance starts would end it.
        var notDetached = Detach.FromTerminal();

        JidotaConfig config;
        try
        {
            config = JidotaConfig.Load(paths);
        }
        catch (ConfigurationException e)
        {
            await error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return ExitCodes.Error;
        }

        var builder = JidotaHost.CreateBuilder(new LoggingOptions { Folder = paths.LogsFolder }, config.ApiPort);
        AddConfiguration(builder.Services, paths, config);
        await using var app = JidotaHost.Build(builder);
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(ServeCommand));
        if (notDetached is not null)
            logger.LogWarning("{reason}", notDetached);

        try
        {
            // Before the first row is written: the recovery writes, and the masker refuses to mask without a set (ticket 14).
            await app.Services.GetRequiredService<IRefreshingSecretMasker>().RefreshAsync(cancellationToken).ConfigureAwait(false);
            // The instance lock, the recovery and the token, then the API on 127.0.0.1 (tickets 30, 31).
            await app.StartAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The message only: none of them holds a secret (the connection string is never put in one, Invariant 11).
            logger.LogError(e, "jidota did not start: {reason}", e.Message);
            await error.WriteLineAsync(e.Message).ConfigureAwait(false);
            return ExitCodes.Error;
        }

        logger.LogInformation("jidota started on {addresses}, process {process}", string.Join(", ", app.Urls), Environment.ProcessId);
        // Until the drain stop of `jidota stop` stops the host (ticket 30).
        await app.WaitForShutdownAsync(CancellationToken.None).ConfigureAwait(false);
        logger.LogInformation("jidota stopped");
        return ExitCodes.Ok;
    }

    /// <summary>
    /// What the host of <see cref="JidotaHost"/> leaves to the command that loads the configuration (the "come from
    /// <c>serve</c>" of its registrations): the data folder, <c>config.json</c>, the local secrets, the Project, the git
    /// folders, the launcher options, the database, and the PostgreSQL connection the masker masks as a whole.
    /// </summary>
    internal static void AddConfiguration(IServiceCollection services, JidotaPaths paths, JidotaConfig config)
    {
        services.AddSingleton(paths);
        services.AddSingleton(config);
        services.AddSingleton(new LocalSecrets(paths));
        services.AddSingleton(GitHubProject.Parse(config.Project));
        services.AddSingleton(GitFolders.From(paths, config));
        services.AddSingleton(AgentLauncherOptions.From(config));
        services.AddSingleton(new SecretMaskerOptions { Postgres = config.Postgres });
        services.AddSingleton(provider => JidotaDatabase.From(config, provider.GetRequiredService<LocalSecrets>(), provider.GetRequiredService<ISecretMasker>()));
    }
}
