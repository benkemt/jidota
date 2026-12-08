using Jidota.Hosts;
using Jidota.Web;
using Jidota.Web.Dashboard;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Jidota;

/// <summary>
/// The host of the running instance (Microsoft.Extensions.Hosting, built-in DI — ARCHITECTURE.md §2.2): a web application,
/// as the poller and the job loop are hosted services in the same host as the local API and the dashboard (ticket 31). Each
/// later ticket registers its services in <see cref="ConfigureServices"/>. It is built only by the commands that need it
/// (`serve`, ticket 32), never for `--help`.
/// </summary>
internal static class JidotaHost
{
    /// <param name="apiPort">The port of the local API, from <c>config.json</c>; on <c>127.0.0.1</c> only.</param>
    public static WebApplicationBuilder CreateBuilder(LoggingOptions logging, int apiPort)
    {
        // The empty builder: no appsettings.json, no environment variable nor argument read as configuration. Nothing but
        // the code below decides where the instance listens, whatever folder it is started from (§6: 127.0.0.1 only).
        // The application is jidota whatever process hosts it (a test host too): the static web assets of the dashboard
        // (ticket 33) are found by its name, jidota.staticwebassets.*.json.
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            ApplicationName = typeof(JidotaHost).Assembly.GetName().Name,
        });
        builder.Logging.AddJidotaLogging(logging);
        builder.WebHost.ListenOnLoopback(apiPort);
        builder.WebHost.UseDashboardAssets();
        ConfigureServices(builder.Services);
        return builder;
    }

    /// <summary>
    /// The instance, with the token check, the routes of the local API (ticket 31) and the dashboard (ticket 33). The web
    /// server starts after every hosted service: the instance lock is held, the jobs recovered and the token written before
    /// the first call is answered.
    /// </summary>
    public static WebApplication Build(WebApplicationBuilder builder)
    {
        var app = builder.Build();
        app.UseLocalApiAndDashboard();
        return app;
    }

    internal static void ConfigureServices(IServiceCollection services)
    {
        // Registrations are added by the tickets that own each module. What "comes from `serve`" below is registered by
        // Cli.ServeCommand.AddConfiguration (ticket 32), from config.json and the data folder.

        // Hosts/ (ticket 07): every external CLI starts through the process runner.
        services.AddSingleton<IProcessRunner, ProcessRunner>();
        services.AddSingleton(new CliRetryOptions());
        services.AddSingleton<CliRetry>();

        // Hosts/Git (ticket 08). Its GitFolders come from config.json (GitFolders.From), registered by
        // the command that loads the configuration (`serve`, ticket 32).
        services.AddSingleton<IGitHost, GitHost>();

        // Recording/ (ticket 14): the masker every row and every PR body goes through. Its secret set is
        // built by RefreshAsync at the start of `serve` (ticket 32) and of each run (ticket 18); it needs
        // LocalSecrets, registered by `serve` with the paths of the data folder.
        services.AddSingleton<ICliTokens, CliTokens>();
        services.AddSingleton<Recording.SecretMasker>();
        services.AddSingleton<Recording.ISecretMasker>(provider => provider.GetRequiredService<Recording.SecretMasker>());
        services.AddSingleton<Recording.IRefreshingSecretMasker>(provider => provider.GetRequiredService<Recording.SecretMasker>());

        // Agents/ (ticket 18): one claude -p per agent run. Its JidotaPaths, JidotaConfig, JidotaDatabase and
        // AgentLauncherOptions (AgentLauncherOptions.From) come from the command that loads the configuration
        // (`serve`, ticket 32).
        services.AddSingleton<Agents.AgentLauncher>();

        // Hosts/GitHub (ticket 09).
        services.AddSingleton<IGitHubHost, GitHubHost>();

        // Jobs/ (ticket 21): the Status of tickets and specs, written after each transition and redone at each
        // poll. Its GitHubProject (GitHubProject.Parse of config.json) and JidotaDatabase come from the command
        // that loads the configuration (`serve`, ticket 32).
        services.AddSingleton<Jobs.StatusWriter>();

        // Jobs/ (ticket 22): turns an eligible ticket into a job; its JidotaPaths and JidotaDatabase come from `serve`.
        services.AddSingleton<Jobs.JobCreation>();

        // Jobs/ (ticket 26): which tickets start, under one lock; a singleton, as that lock must be one per instance
        // (§7.4). Its JidotaConfig and JidotaDatabase come from `serve`.
        services.AddSingleton<Jobs.Scheduler>();

        // Jobs/ (ticket 28): the global pause on quota and auth, one per instance: the agent stages wait on it before
        // every run, the launcher gives it every rate-limit event, `jidota resume` and `jidota status` (tickets 31, 32)
        // read and end it. Its JidotaConfig comes from `serve`.
        services.AddSingleton<Jobs.PauseController>();
        services.AddSingleton<Jobs.IPauseController>(provider => provider.GetRequiredService<Jobs.PauseController>());
        services.AddSingleton<Jobs.IRateLimitObserver>(provider => provider.GetRequiredService<Jobs.PauseController>());

        // Jobs/ (ticket 23): the build, review, rework and approve stages. Its JidotaConfig and JidotaPaths come from `serve`.
        services.AddSingleton<Jobs.AgentStages>();

        // Jobs/ (ticket 24): the pr stage, the draft PR of a job, called by the agent stages and by `approve`.
        services.AddSingleton<Jobs.IPullRequestStage, Jobs.PullRequestDelivery>();

        // Jobs/ (ticket 29): one background loop per job, started by the scheduler and by `rework`, stopped by `cancel`; a
        // singleton, as it holds the loops of the instance. Then the four human actions, the one code path of the CLI and the
        // dashboard (through the local API, ticket 31). Their GitHubProject, JidotaConfig, JidotaPaths and JidotaDatabase come
        // from `serve`.
        services.AddSingleton<Jobs.JobRunner>();
        services.AddSingleton<Jobs.IJobRunner>(provider => provider.GetRequiredService<Jobs.JobRunner>());
        services.AddSingleton<Jobs.HumanActions>();
        services.AddSingleton<Jobs.IHumanActions>(provider => provider.GetRequiredService<Jobs.HumanActions>());

        // Jobs/ (ticket 30): the drain stop of `jidota stop` (through POST /api/stop, ticket 31), read by the scheduler, the
        // runner and the agent stages; then the start of the instance, a hosted service registered before the poller, so the
        // instance lock is held and the jobs recovered before the first poll. Its JidotaDatabase and GitHubProject come from
        // `serve`.
        services.AddSingleton<Jobs.StopSignal>();
        services.AddSingleton<Jobs.DrainStop>();
        services.AddSingleton<Jobs.Recovery>();
        services.AddHostedService<Jobs.InstanceService>();

        // Web/ (ticket 31): the local API — its token, written by a hosted service right after the instance lock is taken (a
        // second `serve`, refused the lock, never replaces the token of the instance that runs), and the status, stop and
        // resume of the instance. Its LocalSecrets and JidotaPaths come from `serve`.
        services.AddLocalApi();

        // Web/ (ticket 33): the Blazor Server dashboard, its jobs query and the client of the API its actions go through. Its
        // JidotaDatabase, JidotaPaths and JidotaConfig come from `serve`.
        services.AddDashboard();

        // Poller/ (ticket 27): a poll at start, then every poll interval, as a hosted service. One PollerService, so that
        // `jidota status` reads the last poll of the one that runs. Its GitHubProject, JidotaConfig and JidotaDatabase
        // come from `serve`.
        services.AddSingleton<Poller.ProjectPoller>();
        services.AddSingleton<Poller.PollerService>();
        services.AddHostedService(provider => provider.GetRequiredService<Poller.PollerService>());

        // Hosts/AzureDevOps (ticket 10).
        services.AddSingleton<IAzureDevOpsHost, AzureDevOpsHost>();

        // Hosts/Docker (ticket 12). The container is provisioned by `jidota init` (ticket 13), which does not
        // build this host: Cli/Init/InitCommand creates its own services.
        services.AddSingleton<IDockerHost, DockerHost>();
        services.AddSingleton<Data.IDatabaseProbe, Data.PostgresProbe>();
        services.AddSingleton(new PostgresContainerOptions());

        // Data/ (ticket 11): JidotaDatabase needs config.json and secrets.json (JidotaDatabase.From),
        // registered by the command that loads the configuration (`serve`, ticket 32). The InstanceLock of
        // JidotaDatabase.StartInstanceAsync is held by Jobs.InstanceService for as long as the host runs (ticket 30).
    }
}
