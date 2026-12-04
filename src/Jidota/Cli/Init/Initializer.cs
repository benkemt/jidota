using Jidota.Data;
using Jidota.Hosts;
using Microsoft.Extensions.Logging;

namespace Jidota.Cli.Init;

/// <summary>The local PostgreSQL container <c>jidota init</c> creates or reuses, and the database in it.</summary>
internal sealed record InitOptions
{
    // The architecture names none of these values. They are the ones of the container tests of ticket 12;
    // the host port is 5433, not PostgreSQL's 5432, so the container does not clash with a PostgreSQL
    // server the owner already runs on the machine. Once config.json exists, its port, database and user
    // are used instead of these defaults.

    public string ContainerName { get; init; } = "jidota-postgres";

    public string VolumeName { get; init; } = "jidota-postgres-data";

    public int Port { get; init; } = 5433;

    public string Database { get; init; } = "jidota";

    public string User { get; init; } = "jidota";
}

/// <summary>
/// <c>jidota init</c> (ARCHITECTURE.md §4 <c>Cli/Init</c>, §6, ticket 13): sets JidoTa up on a machine, in
/// this order, and stops at the first step that fails:
/// <list type="number">
/// <item>checks the prerequisites and reports each one, with the fix of a missing one; init goes no
/// further while one is missing;</item>
/// <item>asks for the GitHub Project of the specs and tickets and the repository of their issues;</item>
/// <item>adds In Review and Needs human to the Status field of the Project when missing;</item>
/// <item>writes <c>config.json</c> (ticket 04), never with the password;</item>
/// <item>creates or reuses the PostgreSQL container, the password in <c>secrets.json</c> (ticket 12), and
/// applies the migrations (ticket 11).</item>
/// </list>
/// A second run is idempotent: the answers of <c>config.json</c> are the defaults, the other fields of
/// <c>config.json</c> are kept, nothing is added twice and nothing is recreated.
/// <para>
/// <c>~/.claude/spec-factory.json</c>, the configuration of the Python spec factory, is not read: JidoTa has
/// one configuration, the one written here.
/// </para>
/// </summary>
internal sealed class Initializer(
    JidotaPaths paths,
    IPrerequisites prerequisites,
    IGitHubHost github,
    PostgresContainer container,
    LocalSecrets secrets,
    ISchemaMigrator migrator,
    TextReader input,
    TextWriter output,
    TextWriter error,
    ILogger<Initializer> logger,
    InitOptions? options = null)
{
    private readonly InitOptions _options = options ?? new();

    /// <returns>0 when JidoTa is set up; 1 otherwise, with the message on <paramref name="error"/> (§6 Errors).</returns>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await SetUpAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Host, Docker, PostgreSQL and configuration failures carry their cause; none of their
            // messages holds the password (Invariant 11).
            logger.LogError("jidota init failed: {message}", e.Message);
            await error.WriteLineAsync($"jidota init failed: {e.Message}").ConfigureAwait(false);
            return 1;
        }
    }

    private async Task<int> SetUpAsync(CancellationToken cancellationToken)
    {
        // 1. Prerequisites.
        var checks = await prerequisites.CheckAsync(cancellationToken).ConfigureAwait(false);
        Report(checks);
        if (checks.Any(c => !c.Present))
        {
            await error.WriteLineAsync("A prerequisite is missing: fix it as shown above, then run `jidota init` again.").ConfigureAwait(false);
            return 1;
        }

        // 2. Questions; the answers of an earlier init are the defaults.
        var existing = ExistingConfig();
        var project = Ask("GitHub Project of the specs and tickets (owner/number)", existing?.Project, ProjectProblem);
        var issuesRepository = Ask("GitHub repository of their issues (owner/repo)", existing?.IssuesRepository, RepositoryProblem);
        if (project is null || issuesRepository is null)
        {
            await error.WriteLineAsync("No answer: run `jidota init` in a terminal.").ConfigureAwait(false);
            return 1;
        }
        project = GitHubProject.Parse(project).ToString();

        // 3. Status options.
        await AddStatusOptionsAsync(GitHubProject.Parse(project), cancellationToken).ConfigureAwait(false);

        // 4. config.json: the fields of an earlier init are kept, the answers replace theirs.
        var postgres = existing?.Postgres ?? new PostgresConnection
        {
            Host = "127.0.0.1", Port = _options.Port, Database = _options.Database, User = _options.User,
        };
        var config = existing is null
            ? new JidotaConfig
            {
                Project = project,
                IssuesRepository = issuesRepository,
                ClonesFolder = paths.DefaultClonesFolder,
                Postgres = postgres,
            }
            : existing with { Project = project, IssuesRepository = issuesRepository };
        config.Save(paths);
        logger.LogInformation("Configuration written to {file}", paths.ConfigFile);
        output.WriteLine($"Configuration: {paths.ConfigFile}");

        // 5. PostgreSQL container, password, tables.
        var spec = new PostgresContainerSpec
        {
            Name = _options.ContainerName,
            Volume = _options.VolumeName,
            Port = postgres.Port,
            User = postgres.User,
            Database = postgres.Database,
        };
        var outcome = await container.ProvisionAsync(spec, cancellationToken).ConfigureAwait(false);
        output.WriteLine(outcome switch
        {
            ProvisionOutcome.Created => $"PostgreSQL: container {spec.Name} created, on 127.0.0.1:{spec.Port}",
            ProvisionOutcome.Started => $"PostgreSQL: container {spec.Name} started, on 127.0.0.1:{spec.Port}",
            _ => $"PostgreSQL: container {spec.Name} already running, on 127.0.0.1:{spec.Port}",
        });

        // ProvisionAsync has stored the password, or used the one already stored.
        var password = secrets.ReadPostgresPassword()
            ?? throw new ConfigurationException("No PostgreSQL password in secrets.json after provisioning the container.");
        await migrator.MigrateAsync(config.Postgres, password, cancellationToken).ConfigureAwait(false);
        logger.LogInformation("Database migrations applied");
        output.WriteLine($"Database: {config.Postgres.Database} up to date");

        output.WriteLine("JidoTa is set up.");
        return 0;
    }

    private void Report(IReadOnlyList<PrerequisiteCheck> checks)
    {
        output.WriteLine("Prerequisites:");
        foreach (var check in checks)
        {
            var detail = check.Detail is null ? "" : $" ({check.Detail})";
            output.WriteLine($"  {(check.Present ? "ok     " : "MISSING")}  {check.Name}{detail}");
            if (!check.Present && check.Fix is not null)
                output.WriteLine($"           fix: {check.Fix}");
        }
    }

    private JidotaConfig? ExistingConfig()
    {
        if (!File.Exists(paths.ConfigFile))
            return null;
        try
        {
            return JidotaConfig.Load(paths);
        }
        catch (ConfigurationException e)
        {
            // Load says to run init again, which would loop: init does not overwrite what it cannot read.
            throw new ConfigurationException($"{paths.ConfigFile} cannot be read ({e.InnerException?.Message ?? e.Message}): " +
                                             "fix it or remove it, then run `jidota init` again.", e);
        }
    }

    /// <summary>
    /// Asks until the answer is valid. An empty answer keeps <paramref name="current"/>; at the end of the
    /// input the answer is <paramref name="current"/> too, so a second init can run unattended.
    /// </summary>
    private string? Ask(string question, string? current, Func<string, string?> problem)
    {
        while (true)
        {
            output.Write(current is null ? $"{question}: " : $"{question} [{current}]: ");
            var line = input.ReadLine();
            if (line is null)
            {
                output.WriteLine();
                return current;
            }

            line = line.Trim();
            if (line.Length == 0 && current is not null)
                return current;
            if ((line.Length == 0 ? "an answer is needed" : problem(line)) is { } reason)
            {
                output.WriteLine($"  {reason}");
                continue;
            }
            return line;
        }
    }

    private static string? ProjectProblem(string answer)
    {
        try
        {
            GitHubProject.Parse(answer);
            return null;
        }
        catch (ArgumentException)
        {
            return $"'{answer}' is not <owner>/<number>, e.g. benkemt/2";
        }
    }

    private static string? RepositoryProblem(string answer) =>
        GitHubHost.IsRepository(answer) ? null : $"'{answer}' is not <owner>/<repo>";

    private async Task AddStatusOptionsAsync(GitHubProject project, CancellationToken cancellationToken)
    {
        var field = await github.StatusFieldAsync(project, cancellationToken).ConfigureAwait(false)
            ?? throw new ConfigurationException($"The Project {project} has no single-select Status field: add one, then run `jidota init` again.");

        var existing = await github.SingleSelectOptionsAsync(field.FieldId, cancellationToken).ConfigureAwait(false);
        var options = StatusOptions.WithJidotaOptions(existing);
        if (options is null)
        {
            output.WriteLine($"Status: {StatusOptions.InReview} and {StatusOptions.NeedsHuman} already in {project}");
            return;
        }

        await github.UpdateSingleSelectOptionsAsync(field.FieldId, options, cancellationToken).ConfigureAwait(false);
        var added = string.Join(" and ", options.Where(o => o.Id is null).Select(o => o.Name));
        logger.LogInformation("Status options {added} added to the Project {project}", added, project.ToString());
        output.WriteLine($"Status: {added} added to {project}");
    }
}
