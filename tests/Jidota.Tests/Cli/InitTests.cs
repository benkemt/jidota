using System.Text.Json;
using Jidota.Cli.Init;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Tests.Hosts;
using NSubstitute;

namespace Jidota.Tests.Cli;

/// <summary>Fakes of every host of <c>jidota init</c>, on a temporary data folder.</summary>
internal sealed class InitBed : IDisposable
{
    public const string NoSuchContainer = "Error response from daemon: No such container: jidota-postgres";
    public const string Running = """[{"Id":"abc","State":{"Status":"running","Running":true}}]""";
    public const string FieldId = "PVTSSF_lAHOAXMC3M4Bna5tzhl_oLw";

    public static readonly IReadOnlyList<SingleSelectOption> Four =
    [
        new("f75ad846", "Todo", "GREEN", "This item hasn't been started"),
        new("8f4d7914", "Ready", "GREEN", ""),
        new("47fc9ee4", "In Progress", "YELLOW", "This is actively being worked on"),
        new("98236657", "Done", "PURPLE", "This has been completed"),
    ];

    public static readonly IReadOnlyList<SingleSelectOption> Six =
        [.. Four.Take(3), new("a6b8aec1", "In Review", "BLUE", "x"), new("12696f67", "Needs human", "RED", "y"), Four[3]];

    public string Data { get; } = Directory.CreateTempSubdirectory("jidota-init-").FullName;

    public JidotaPaths Paths => new(Data);

    public LocalSecrets Secrets => new(Paths);

    public FakeCli Cli { get; } = PrerequisitesTests.AllPresent();

    public IGitHubHost GitHub { get; } = Substitute.For<IGitHubHost>();

    public FakeProbe Probe { get; } = new();

    public FakeMigrator Migrator { get; } = new();

    public ListLogger<Initializer> Log { get; } = new();

    public StringWriter Output { get; private set; } = new();

    public StringWriter Error { get; private set; } = new();

    public InitBed(IReadOnlyList<SingleSelectOption>? options = null)
    {
        GitHub.StatusFieldAsync(Arg.Any<GitHubProject>(), Arg.Any<CancellationToken>())
            .Returns(new ProjectStatusField(FieldId, new Dictionary<string, string>()));
        StatusOptionsAre(options ?? Four);
        Cli.Fail("container inspect", NoSuchContainer, fileName: "docker");
    }

    public void StatusOptionsAre(IReadOnlyList<SingleSelectOption> options) =>
        GitHub.SingleSelectOptionsAsync(FieldId, Arg.Any<CancellationToken>()).Returns(options);

    public void Dispose() => Directory.Delete(Data, recursive: true);

    /// <summary>Runs init with <paramref name="input"/> typed in; output and error are those of this run.</summary>
    public Task<int> RunAsync(string input)
    {
        Output = new StringWriter();
        Error = new StringWriter();
        var container = new PostgresContainer(new DockerHost(Cli), Secrets, Probe, new ListLogger<PostgresContainer>(),
            new PostgresContainerOptions { PollDelay = TimeSpan.FromMilliseconds(1) });
        return new Initializer(Paths, new Prerequisites(Cli), GitHub, container, Secrets, Migrator,
            new StringReader(input), Output, Error, Log).RunAsync();
    }

    public IEnumerable<string[]> Docker => Cli.Calls.Where(c => c.FileName == "docker" && c.Arguments[0] != "version").Select(c => c.Arguments.ToArray());

    public sealed class FakeProbe : IDatabaseProbe
    {
        public Task<bool> AcceptsConnectionAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    public sealed class FakeMigrator : ISchemaMigrator
    {
        public List<(PostgresConnection Connection, string Password)> Calls { get; } = [];

        public Task MigrateAsync(PostgresConnection postgres, string password, CancellationToken cancellationToken = default)
        {
            Calls.Add((postgres, password));
            return Task.CompletedTask;
        }
    }
}

// Ticket 13, Category=Unit: fakes for every host (claude, gh, az, git, docker, the database).
[Trait("Category", "Unit")]
public sealed class InitTests : IDisposable
{
    private const string Answers = "benkemt/2\nbenkemt/spec-demo\n";

    private readonly InitBed _bed = new();

    public void Dispose() => _bed.Dispose();

    private Task<IReadOnlyList<SingleSelectOption>> SentOptions()
    {
        var call = _bed.GitHub.ReceivedCalls().Single(c => c.GetMethodInfo().Name == nameof(IGitHubHost.UpdateSingleSelectOptionsAsync));
        return Task.FromResult((IReadOnlyList<SingleSelectOption>)call.GetArguments()[1]!);
    }

    [Fact]
    public async Task A_missing_gh_scope_is_reported_with_the_refresh_command_and_nothing_is_done()
    {
        _bed.Cli.Answer("auth status", PrerequisitesTests.GhAuthStatus.Replace("project, ", ""), fileName: "gh");

        var exit = await _bed.RunAsync(Answers);

        Assert.Equal(1, exit);
        var output = _bed.Output.ToString();
        Assert.Contains($"MISSING  {Prerequisites.GitHub}", output);
        Assert.Contains("fix: run `gh auth refresh -s project`", output);
        Assert.Contains($"ok       {Prerequisites.Claude}", output);
        Assert.Contains("run `jidota init` again", _bed.Error.ToString());
        // Stopped after the report: no question, no Status call, no file, no container.
        Assert.DoesNotContain("GitHub Project of the specs", output);
        Assert.Empty(_bed.GitHub.ReceivedCalls());
        Assert.False(File.Exists(_bed.Paths.ConfigFile));
        Assert.Empty(_bed.Docker);
        Assert.Empty(_bed.Migrator.Calls);
    }

    [Fact]
    public async Task All_present_gives_an_all_green_report_and_sets_everything_up()
    {
        var exit = await _bed.RunAsync(Answers);

        Assert.Equal(0, exit);
        Assert.Equal("", _bed.Error.ToString());
        var output = _bed.Output.ToString();
        Assert.DoesNotContain("MISSING", output);
        Assert.Equal(5, output.Split('\n').Count(l => l.StartsWith("  ok ", StringComparison.Ordinal)));
        Assert.Contains("Status: In Review and Needs human added to benkemt/2", output);
        Assert.Contains("PostgreSQL: container jidota-postgres created, on 127.0.0.1:5433", output);
        Assert.Contains("JidoTa is set up.", output);

        // config.json holds every field, and no password.
        var password = _bed.Secrets.ReadPostgresPassword();
        Assert.False(string.IsNullOrEmpty(password));
        var json = File.ReadAllText(_bed.Paths.ConfigFile);
        Assert.DoesNotContain(password!, json);
        var fields = JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).ToHashSet();
        Assert.Superset(fields, new HashSet<string>
        {
            "project", "issuesRepository", "pollIntervalMinutes", "parallelJobs", "reviewers", "maxReworkRounds",
            "runDurationMinutes", "runBudgetUsd", "clonesFolder", "postgres", "apiPort",
        });
        var config = JidotaConfig.Load(_bed.Paths);
        Assert.Equal(("benkemt/2", "benkemt/spec-demo"), (config.Project, config.IssuesRepository));
        Assert.Equal((5, 3, 2), (config.PollIntervalMinutes, config.ParallelJobs, config.MaxReworkRounds));
        Assert.Equal(["security", "code"], config.Reviewers);
        Assert.Equal(_bed.Paths.DefaultClonesFolder, config.ClonesFolder);
        Assert.Equal(new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" }, config.Postgres);

        // Container created (ticket 12), then the migrations applied with the stored password.
        Assert.Single(_bed.Docker, a => a[0] == "run");
        Assert.Equal((config.Postgres, password), Assert.Single(_bed.Migrator.Calls));

        // The password is shown nowhere.
        Assert.DoesNotContain(password!, output);
        Assert.DoesNotContain(_bed.Log.Entries, e => e.Message.Contains(password!));
    }

    [Fact]
    public async Task Four_status_options_get_exactly_two_added_the_four_sent_unchanged_with_their_ids()
    {
        await _bed.RunAsync(Answers);

        var sent = await SentOptions();
        Assert.Equal(6, sent.Count);
        Assert.All(InitBed.Four, option => Assert.Contains(option, sent));
        var added = sent.Except(InitBed.Four).ToList();
        Assert.Equal([StatusOptions.InReview, StatusOptions.NeedsHuman], added.Select(o => o.Name));
        Assert.All(added, o => Assert.Null(o.Id));
        Assert.Equal(["Todo", "Ready", "In Progress", "In Review", "Needs human", "Done"], sent.Select(o => o.Name));
    }

    [Fact]
    public async Task A_field_that_already_has_six_options_gets_no_call()
    {
        _bed.StatusOptionsAre(InitBed.Six);

        Assert.Equal(0, await _bed.RunAsync(Answers));

        await _bed.GitHub.DidNotReceiveWithAnyArgs().UpdateSingleSelectOptionsAsync(default!, default!, default);
        Assert.Contains("Status: In Review and Needs human already in benkemt/2", _bed.Output.ToString());
    }

    [Fact]
    public async Task A_field_with_one_of_the_two_gets_only_the_other()
    {
        _bed.StatusOptionsAre([.. InitBed.Six.Where(o => o.Name != StatusOptions.NeedsHuman)]);

        await _bed.RunAsync(Answers);

        var sent = await SentOptions();
        Assert.Equal(["Todo", "Ready", "In Progress", "In Review", "Needs human", "Done"], sent.Select(o => o.Name));
        Assert.Equal([StatusOptions.NeedsHuman], sent.Where(o => o.Id is null).Select(o => o.Name));
    }

    [Fact]
    public async Task A_second_run_with_an_existing_config_sends_no_status_mutation_and_no_docker_run()
    {
        Assert.Equal(0, await _bed.RunAsync(Answers));
        // The first run added the two options and created the container: GitHub and Docker now say so.
        _bed.StatusOptionsAre(InitBed.Six);
        _bed.Cli.Answer("container inspect", InitBed.Running, fileName: "docker");
        // An owner's edit of config.json is kept.
        var edited = JidotaConfig.Load(_bed.Paths) with { ParallelJobs = 4 };
        edited.Save(_bed.Paths);
        var before = File.ReadAllText(_bed.Paths.ConfigFile);
        var password = _bed.Secrets.ReadPostgresPassword();
        _bed.GitHub.ClearReceivedCalls();
        _bed.Cli.Calls.Clear();

        // Enter twice: the answers of the first run are the defaults.
        var exit = await _bed.RunAsync("\n\n");

        Assert.Equal(0, exit);
        var output = _bed.Output.ToString();
        Assert.Contains("GitHub Project of the specs and tickets (owner/number) [benkemt/2]:", output);
        Assert.Contains("GitHub repository of their issues (owner/repo) [benkemt/spec-demo]:", output);
        await _bed.GitHub.DidNotReceiveWithAnyArgs().UpdateSingleSelectOptionsAsync(default!, default!, default);
        Assert.DoesNotContain(_bed.Docker, a => a[0] is "run" or "start" or "rm" or "volume");
        Assert.Contains("PostgreSQL: container jidota-postgres already running", output);
        Assert.Equal(before, File.ReadAllText(_bed.Paths.ConfigFile));
        Assert.Equal(4, JidotaConfig.Load(_bed.Paths).ParallelJobs);
        Assert.Equal(password, _bed.Secrets.ReadPostgresPassword());
    }

    [Fact]
    public async Task Without_a_terminal_a_second_run_keeps_the_answers()
    {
        await _bed.RunAsync(Answers);

        Assert.Equal(0, await _bed.RunAsync(""));

        Assert.Equal(("benkemt/2", "benkemt/spec-demo"), (JidotaConfig.Load(_bed.Paths).Project, JidotaConfig.Load(_bed.Paths).IssuesRepository));
    }

    [Fact]
    public async Task A_new_answer_replaces_the_default()
    {
        await _bed.RunAsync(Answers);

        await _bed.RunAsync("benkemt/3\n\n");

        Assert.Equal(("benkemt/3", "benkemt/spec-demo"), (JidotaConfig.Load(_bed.Paths).Project, JidotaConfig.Load(_bed.Paths).IssuesRepository));
    }

    [Fact]
    public async Task An_invalid_answer_is_asked_again()
    {
        var exit = await _bed.RunAsync("benkemt\n\nbenkemt/2\nnot a repo\nbenkemt/spec-demo\n");

        Assert.Equal(0, exit);
        var output = _bed.Output.ToString();
        Assert.Contains("'benkemt' is not <owner>/<number>", output);
        Assert.Contains("an answer is needed", output);
        Assert.Contains("'not a repo' is not <owner>/<repo>", output);
        Assert.Equal("benkemt/spec-demo", JidotaConfig.Load(_bed.Paths).IssuesRepository);
    }

    [Fact]
    public async Task No_answer_on_a_first_run_fails_before_anything_is_written()
    {
        Assert.Equal(1, await _bed.RunAsync(""));

        Assert.Contains("No answer", _bed.Error.ToString());
        Assert.False(File.Exists(_bed.Paths.ConfigFile));
        Assert.Empty(_bed.GitHub.ReceivedCalls());
    }

    [Fact]
    public async Task A_project_with_no_status_field_fails_with_the_reason()
    {
        _bed.GitHub.StatusFieldAsync(Arg.Any<GitHubProject>(), Arg.Any<CancellationToken>()).Returns((ProjectStatusField?)null);

        Assert.Equal(1, await _bed.RunAsync(Answers));

        Assert.Contains("has no single-select Status field", _bed.Error.ToString());
        Assert.False(File.Exists(_bed.Paths.ConfigFile));
    }

    [Fact]
    public async Task An_unreadable_config_is_not_overwritten()
    {
        Directory.CreateDirectory(_bed.Paths.Root);
        File.WriteAllText(_bed.Paths.ConfigFile, "{ not json");

        Assert.Equal(1, await _bed.RunAsync(Answers));

        Assert.Contains("fix it or remove it", _bed.Error.ToString());
        Assert.Equal("{ not json", File.ReadAllText(_bed.Paths.ConfigFile));
    }

    [Fact]
    public void The_root_command_has_init()
    {
        var output = new StringWriter();
        var exit = Jidota.Cli.JidotaCommand.Create().Parse(["init", "--help"])
            .Invoke(new System.CommandLine.InvocationConfiguration { Output = output, Error = new StringWriter() });

        Assert.Equal(0, exit);
        Assert.Contains("Status options", output.ToString());
    }
}
