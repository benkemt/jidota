using System.Text.Json;
using System.Text.Json.Nodes;
using Jidota.Agents.Settings;
using Jidota.Hosts;

namespace Jidota.Tests.Agents;

// Ticket 17: the --settings file of each code repository.
[Trait("Category", "Unit")]
public sealed class RepositorySettingsTests : IDisposable
{
    private readonly string _data = Directory.CreateTempSubdirectory("jidota-settings-").FullName;
    private readonly JidotaPaths _paths;
    private readonly RepositorySettings _settings;

    private static readonly RemoteRepository DemoApp = RemoteRepository.Parse("https://github.com/benkemt/demo-app.git")!;
    private static readonly RemoteRepository AdoApp = RemoteRepository.Parse("https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app")!;

    public RepositorySettingsTests()
    {
        _paths = new JidotaPaths(_data);
        _settings = new RepositorySettings(_paths);
    }

    public void Dispose() => Directory.Delete(_data, recursive: true);

    // The commands come from the repos section of config.json, as the owner writes it: read back with Load.
    private JidotaConfig Config(string reposJson)
    {
        Directory.CreateDirectory(_paths.Root);
        File.WriteAllText(_paths.ConfigFile, $$"""
            {
              "project": "benkemt/2",
              "issuesRepository": "benkemt/specs",
              "postgres": { "host": "127.0.0.1", "port": 5433, "database": "jidota", "user": "jidota" },
              "repos": {{reposJson}}
            }
            """);
        return JidotaConfig.Load(_paths);
    }

    private static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path))!.AsObject();

    private static List<string> Rules(JsonObject settings, string list) =>
        [.. settings["permissions"]![list]!.AsArray().Select(r => r!.GetValue<string>())];

    [Fact]
    public void A_repository_section_gives_its_commands_in_allow_and_the_fixed_denials()
    {
        var config = Config("""{ "GitHub.com/Benkemt/Demo-App": { "allowedCommands": ["dotnet build:*", "dotnet test:*"] } }""");

        var path = _settings.Write(DemoApp, config);

        var settings = Read(path);
        var allow = Rules(settings, "allow");
        Assert.Contains("Bash(dotnet build:*)", allow);
        Assert.Contains("Bash(dotnet test:*)", allow);
        Assert.Equal(["WebFetch", "WebSearch", "Bash(git push:*)", "Bash(git stash:*)"], Rules(settings, "deny"));
        Assert.Equal(
            ["Read", "Grep", "Glob", "Bash(git status:*)", "Bash(git diff:*)", "Bash(git log:*)", "Bash(git show:*)",
             "Bash(git branch --show-current)", "Bash(git rev-parse:*)", "Bash(git grep:*)", "Bash(git add:*)",
             "Bash(git commit:*)", "Bash(git checkout --:*)", "Bash(git merge:*)", "Bash(dotnet build:*)", "Bash(dotnet test:*)"],
            allow);
    }

    [Fact]
    public void A_repository_without_a_section_gets_no_build_or_test_command_and_the_same_denials()
    {
        var config = Config("""{ "github.com/benkemt/other": { "allowedCommands": ["npm test:*"] } }""");

        var settings = Read(_settings.Write(DemoApp, config));

        Assert.DoesNotContain(Rules(settings, "allow"), r => r.StartsWith("Bash(", StringComparison.Ordinal) && !r.StartsWith("Bash(git ", StringComparison.Ordinal));
        Assert.Equal(["WebFetch", "WebSearch", "Bash(git push:*)", "Bash(git stash:*)"], Rules(settings, "deny"));
    }

    [Fact]
    public void One_file_per_repository_under_the_settings_folder_of_jidota()
    {
        var config = Config("{}");

        var github = _settings.Write(DemoApp, config);
        var ado = _settings.Write(AdoApp, config);

        Assert.Equal(Path.Combine(_data, "jidota", "settings", "github.com", "benkemt", "demo-app.json"), github);
        Assert.Equal(Path.Combine(_data, "jidota", "settings", "dev.azure.com", "demo-org", "demo project", "demo-app.json"), ado);
        Assert.True(File.Exists(github));
        Assert.True(File.Exists(ado));
        // The same repository through another remote form is the same file.
        Assert.Equal(github, _settings.PathOf(RemoteRepository.Parse("git@github.com:BenKemt/Demo-App.git")!));
        Assert.Empty(Directory.EnumerateFiles(_paths.SettingsFolder, "*.tmp", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{ "github.com/benkemt/demo-app": { "allowedCommands": ["dotnet build:*", "npm run lint:*"] } }""")]
    public void No_sandbox_key_and_no_bypass_mode_in_any_generated_file(string repos)
    {
        var path = _settings.Write(DemoApp, Config(repos));

        var text = File.ReadAllText(path);
        var settings = Read(path);
        Assert.Equal(["permissions"], settings.Select(p => p.Key));
        Assert.DoesNotContain("sandbox", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("bypass", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("dangerously", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("acceptEdits", settings["permissions"]!["defaultMode"]!.GetValue<string>());
    }

    [Fact]
    public void Writes_are_left_to_acceptEdits_no_rule_grants_an_edit_anywhere()
    {
        var settings = Read(_settings.Write(DemoApp, Config("""{ "github.com/benkemt/demo-app": { "allowedCommands": ["dotnet build:*"] } }""")));

        // acceptEdits accepts edits in the working directory (the worktree) and the --add-dir folders (the
        // job folder) of each run; no Edit, Write or NotebookEdit rule names any other path.
        string[] editTools = ["Edit", "Write", "NotebookEdit", "MultiEdit"];
        Assert.DoesNotContain(Rules(settings, "allow"), r => editTools.Any(t => r == t || r.StartsWith(t + "(", StringComparison.Ordinal)));
        Assert.Equal(["permissions"], settings.Select(p => p.Key));
        Assert.Equal(["defaultMode", "allow", "deny"], settings["permissions"]!.AsObject().Select(p => p.Key));
    }

    [Fact]
    public void The_file_is_rewritten_only_when_the_configuration_of_the_repository_changes()
    {
        var path = _settings.Write(DemoApp, Config("""{ "github.com/benkemt/demo-app": { "allowedCommands": ["dotnet build:*"] } }"""));
        var written = DateTime.UtcNow.AddHours(-1);
        File.SetLastWriteTimeUtc(path, written);

        _settings.Write(DemoApp, Config("""{ "github.com/benkemt/demo-app": { "allowedCommands": ["dotnet build:*"] } }"""));
        Assert.Equal(written, File.GetLastWriteTimeUtc(path));

        _settings.Write(DemoApp, Config("""{ "github.com/benkemt/demo-app": { "allowedCommands": ["dotnet build:*", "dotnet test:*"] } }"""));
        Assert.NotEqual(written, File.GetLastWriteTimeUtc(path));
        Assert.Contains("Bash(dotnet test:*)", Rules(Read(path), "allow"));
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bash(dotnet build:*)")]
    public void A_command_that_is_empty_or_already_wrapped_is_refused(string command)
    {
        var config = Config(JsonSerializer.Serialize(new Dictionary<string, object> { ["github.com/benkemt/demo-app"] = new { allowedCommands = new[] { command } } }));

        Assert.Throws<ConfigurationException>(() => _settings.Write(DemoApp, config));
    }

    [Fact]
    public void A_configuration_without_repos_still_loads_and_saves_it()
    {
        Directory.CreateDirectory(_paths.Root);
        File.WriteAllText(_paths.ConfigFile, """
            { "project": "benkemt/2", "issuesRepository": "benkemt/specs",
              "postgres": { "host": "127.0.0.1", "port": 5433, "database": "jidota", "user": "jidota" } }
            """);

        Assert.Null(JidotaConfig.Load(_paths).Repos);
        Assert.Empty(RepositorySettings.CommandsOf(DemoApp, JidotaConfig.Load(_paths)));
        var config = Config("""{ "github.com/benkemt/demo-app": { "allowedCommands": ["dotnet build:*"] } }""");
        config.Save(_paths);
        Assert.Equal(["dotnet build:*"], JidotaConfig.Load(_paths).Repos!["github.com/benkemt/demo-app"].AllowedCommands);
    }
}
