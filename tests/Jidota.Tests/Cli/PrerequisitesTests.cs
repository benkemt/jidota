using Jidota.Hosts;
using Jidota.Tests.Hosts;

namespace Jidota.Tests.Cli;

// Ticket 13. No CLI is started: a fake runner answers for claude, gh, az, git and docker, as they did on
// the owner's machine (claude 2.1.336, gh 2.83.0, az 2.61.0, git 2.55.0, docker 29.8.1).
[Trait("Category", "Unit")]
public sealed class PrerequisitesTests
{
    internal const string ClaudeSignedIn = """{ "loggedIn": true, "authMethod": "claude.ai", "apiProvider": "firstParty" }""";
    internal const string AzWithDevOps = """{ "azure-cli": "2.61.0", "azure-cli-core": "2.61.0", "extensions": { "azure-devops": "1.0.4" } }""";

    internal static string GhAuthStatus => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", "auth-status.json"));

    /// <summary>A fake runner on which every prerequisite is present.</summary>
    internal static FakeCli AllPresent()
    {
        var cli = new FakeCli();
        cli.Answer("auth status", ClaudeSignedIn, fileName: "claude");
        cli.Answer("auth status", GhAuthStatus, fileName: "gh");
        cli.Answer("version --output json", AzWithDevOps, fileName: "az");
        cli.Answer("--version", "git version 2.55.0.windows.4\n", fileName: "git");
        cli.Answer("version --format", "29.8.1\n", fileName: "docker");
        return cli;
    }

    private static async Task<Dictionary<string, PrerequisiteCheck>> CheckAsync(FakeCli cli) =>
        (await new Prerequisites(cli).CheckAsync()).ToDictionary(c => c.Name);

    [Fact]
    public async Task All_present_gives_five_present_checks_in_order()
    {
        var cli = AllPresent();

        var checks = await new Prerequisites(cli).CheckAsync();

        Assert.Equal(
            [Prerequisites.Claude, Prerequisites.GitHub, Prerequisites.AzureDevOps, Prerequisites.Git, Prerequisites.Docker],
            checks.Select(c => c.Name));
        Assert.All(checks, c => Assert.True(c.Present, c.Name));
        Assert.All(checks, c => Assert.Null(c.Fix));
        string[][] expected =
        [
            ["claude", "auth", "status", "--json"],
            ["gh", "auth", "status", "--active", "--hostname", "github.com", "--json", "hosts"],
            ["az", "version", "--output", "json"],
            ["git", "--version"],
            ["docker", "version", "--format", "{{.Server.Version}}"],
        ];
        Assert.Equal(
            expected.Select(a => string.Join(" ", a)).Order(),
            cli.Calls.Select(c => string.Join(" ", [c.FileName, .. c.Arguments])).Order());
        // Never the token: gh prints it only with --show-token.
        Assert.DoesNotContain(cli.Calls, c => c.Arguments.Contains("--show-token"));
        Assert.All(cli.Calls, c => Assert.Equal(Prerequisites.CheckTimeout, c.Timeout));
    }

    [Fact]
    public async Task A_gh_session_without_the_project_scope_is_missing_with_the_refresh_command()
    {
        var cli = AllPresent();
        cli.Answer("auth status", GhAuthStatus.Replace("gist, project, read:org", "gist, read:project, read:org"), fileName: "gh");

        var gh = (await CheckAsync(cli))[Prerequisites.GitHub];

        Assert.False(gh.Present);
        Assert.Equal("run `gh auth refresh -s project`", gh.Fix);
        Assert.Contains("no project scope", gh.Detail);
    }

    [Fact]
    public async Task A_gh_not_signed_in_is_missing_with_the_login_command()
    {
        var cli = AllPresent();
        cli.Answer("auth status", """{"hosts":{}}""", fileName: "gh");

        var gh = (await CheckAsync(cli))[Prerequisites.GitHub];

        Assert.False(gh.Present);
        Assert.Equal("run `gh auth login -s project`", gh.Fix);
    }

    [Fact]
    public async Task Each_missing_prerequisite_comes_with_its_fix()
    {
        var cli = AllPresent();
        cli.Answer("auth status", """{ "loggedIn": false, "authMethod": "none", "apiProvider": "firstParty" }""", fileName: "claude");
        cli.Answer("version --output json", """{ "azure-cli": "2.61.0", "extensions": {} }""", fileName: "az");
        cli.NotOnPath("git");
        cli.Fail("version --format", "Cannot connect to the Docker daemon at unix:///var/run/docker.sock. Is the docker daemon running?", fileName: "docker");

        var checks = await CheckAsync(cli);

        Assert.False(checks[Prerequisites.Claude].Present);
        Assert.Equal("run `claude auth login`", checks[Prerequisites.Claude].Fix);
        Assert.False(checks[Prerequisites.AzureDevOps].Present);
        Assert.Equal("run `az extension add --name azure-devops`", checks[Prerequisites.AzureDevOps].Fix);
        Assert.False(checks[Prerequisites.Git].Present);
        Assert.Contains("install git", checks[Prerequisites.Git].Fix);
        Assert.Contains("not found on PATH", checks[Prerequisites.Git].Detail);
        Assert.False(checks[Prerequisites.Docker].Present);
        Assert.Contains("start Docker", checks[Prerequisites.Docker].Fix);
        Assert.Contains("Is the docker daemon running?", checks[Prerequisites.Docker].Detail);
        Assert.True(checks[Prerequisites.GitHub].Present);
    }

    [Fact]
    public async Task A_cli_that_is_not_installed_says_to_install_it()
    {
        var cli = AllPresent();
        cli.NotOnPath("claude");
        cli.NotOnPath("az");

        var checks = await CheckAsync(cli);

        Assert.StartsWith("install Claude Code", checks[Prerequisites.Claude].Fix);
        Assert.EndsWith("`claude auth login`", checks[Prerequisites.Claude].Fix);
        Assert.StartsWith("install the Azure CLI", checks[Prerequisites.AzureDevOps].Fix);
    }
}
