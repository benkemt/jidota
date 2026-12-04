using System.Text.Json;

namespace Jidota.Hosts;

/// <summary>
/// One prerequisite of jidota, as <c>jidota init</c> reports it: present, or missing with how to fix it.
/// </summary>
/// <param name="Name">What is checked, e.g. <c>gh signed in with the project scope</c>.</param>
/// <param name="Fix">What to run or do; <c>null</c> when present.</param>
/// <param name="Detail">What was found (the cause of a missing one); never a token or other secret.</param>
internal sealed record PrerequisiteCheck(string Name, bool Present, string? Fix = null, string? Detail = null);

/// <summary>
/// The prerequisites of jidota (ARCHITECTURE.md §3, ticket 13): <c>claude</c> signed in, <c>gh</c> signed in
/// with the <c>project</c> scope, <c>az</c> with the <c>azure-devops</c> extension, <c>git</c>, Docker
/// running. Checked through the CLIs themselves, with the owner's sessions (§9.1).
/// </summary>
internal interface IPrerequisites
{
    /// <summary>Every check, always in the order above, whatever their result.</summary>
    Task<IReadOnlyList<PrerequisiteCheck>> CheckAsync(CancellationToken cancellationToken = default);
}

internal sealed class Prerequisites(IProcessRunner runner) : IPrerequisites
{
    public const string Claude = "claude signed in";
    public const string GitHub = "gh signed in with the project scope";
    public const string AzureDevOps = "az with the azure-devops extension";
    public const string Git = "git";
    public const string Docker = "Docker running";

    /// <summary>
    /// Not given by the architecture. Each check is a local command, or one call to its service
    /// (<c>gh auth status</c>); <c>az version</c> starts Python and takes a few seconds. 60 s keeps init
    /// from hanging on a CLI that waits for something, without failing a slow but working one.
    /// </summary>
    internal static readonly TimeSpan CheckTimeout = TimeSpan.FromSeconds(60);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<IReadOnlyList<PrerequisiteCheck>> CheckAsync(CancellationToken cancellationToken = default)
    {
        // Independent of one another: run together, reported in a fixed order.
        Task<PrerequisiteCheck>[] checks =
        [
            ClaudeAsync(cancellationToken),
            GitHubAsync(cancellationToken),
            AzureDevOpsAsync(cancellationToken),
            GitAsync(cancellationToken),
            DockerAsync(cancellationToken),
        ];
        return await Task.WhenAll(checks).ConfigureAwait(false);
    }

    // `claude auth status` prints JSON by default (2.1.336); loggedIn is false when signed out.
    private async Task<PrerequisiteCheck> ClaudeAsync(CancellationToken cancellationToken)
    {
        const string signIn = "run `claude auth login`";
        var (result, notFound) = await RunAsync("claude", ["auth", "status", "--json"], cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
            return new(Claude, false, "install Claude Code (https://claude.com/claude-code), then " + signIn, notFound);
        if (Read<ClaudeAuthStatus>(result!.Stdout) is { LoggedIn: true })
            return new(Claude, true);
        return new(Claude, false, signIn, result.Succeeded ? "not signed in" : CliErrors.Message(result));
    }

    // `gh auth status --json hosts` exits 0 whatever the state of the session (gh auth status --help,
    // gh 2.83.0); the token itself is never asked for (no --show-token).
    private async Task<PrerequisiteCheck> GitHubAsync(CancellationToken cancellationToken)
    {
        const string signIn = "run `gh auth login -s project`";
        var (result, notFound) = await RunAsync("gh", ["auth", "status", "--active", "--hostname", "github.com", "--json", "hosts"],
            cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
            return new(GitHub, false, "install the GitHub CLI (https://cli.github.com), then " + signIn, notFound);
        if (!result!.Succeeded)
            return new(GitHub, false, signIn, CliErrors.Message(result));

        var account = Read<GhAuthStatus>(result.Stdout)?.Hosts?.GetValueOrDefault("github.com")?.FirstOrDefault(a => a.Active);
        if (account is not { State: "success" })
            return new(GitHub, false, signIn, account is null ? "not signed in to github.com" : $"the session of {account.Login} is not valid");

        // Every gh project command needs the project scope (§11 Traps); read:project cannot write a Status.
        var scopes = (account.Scopes ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        return scopes.Contains("project")
            ? new(GitHub, true, Detail: account.Login)
            : new(GitHub, false, $"run `{GitHubHost.ScopeHint}`", $"the session of {account.Login} has no project scope");
    }

    // `az version` lists the installed extensions: one command for the CLI and the extension.
    private async Task<PrerequisiteCheck> AzureDevOpsAsync(CancellationToken cancellationToken)
    {
        const string addExtension = "run `az extension add --name azure-devops`";
        var (result, notFound) = await RunAsync("az", ["version", "--output", "json"], cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
            return new(AzureDevOps, false, "install the Azure CLI (https://aka.ms/azure-cli), then " + addExtension, notFound);
        if (!result!.Succeeded)
            return new(AzureDevOps, false, addExtension, CliErrors.Message(result));
        return Read<AzVersion>(result.Stdout)?.Extensions?.ContainsKey("azure-devops") == true
            ? new(AzureDevOps, true)
            : new(AzureDevOps, false, addExtension, "the azure-devops extension is not installed");
    }

    private async Task<PrerequisiteCheck> GitAsync(CancellationToken cancellationToken)
    {
        var (result, notFound) = await RunAsync("git", ["--version"], cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
            return new(Git, false, "install git (https://git-scm.com)", notFound);
        return result!.Succeeded
            ? new(Git, true, Detail: result.Stdout.Trim())
            : new(Git, false, "reinstall git (https://git-scm.com)", CliErrors.Message(result));
    }

    // The server version is only given when the daemon answers: the client alone is not enough.
    private async Task<PrerequisiteCheck> DockerAsync(CancellationToken cancellationToken)
    {
        const string start = "start Docker (Docker Desktop on Windows, `sudo systemctl start docker` on Linux)";
        var (result, notFound) = await RunAsync("docker", ["version", "--format", "{{.Server.Version}}"], cancellationToken).ConfigureAwait(false);
        if (notFound is not null)
            return new(Docker, false, "install Docker (https://docs.docker.com/get-docker/), then " + start, notFound);
        return result!.Succeeded && result.Stdout.Trim().Length > 0
            ? new(Docker, true, Detail: "server " + result.Stdout.Trim())
            : new(Docker, false, start, CliErrors.Message(result));
    }

    // A CLI that is not on PATH is a missing prerequisite, not a failure of init.
    private async Task<(ProcessResult? Result, string? NotFound)> RunAsync(string fileName, string[] arguments, CancellationToken cancellationToken)
    {
        try
        {
            var result = await runner.RunAsync(new ProcessRequest(fileName, arguments) { Timeout = CheckTimeout }, cancellationToken)
                .ConfigureAwait(false);
            return (result, null);
        }
        catch (ProcessStartException e)
        {
            return (null, e.Message);
        }
    }

    private static T? Read<T>(string stdout) where T : class
    {
        try
        {
            return JsonSerializer.Deserialize<T>(stdout, Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private sealed record ClaudeAuthStatus(bool LoggedIn);

    private sealed record GhAuthStatus(Dictionary<string, List<GhAccount>>? Hosts);

    private sealed record GhAccount(string State, bool Active, string? Login, string? Scopes);

    private sealed record AzVersion(Dictionary<string, string>? Extensions);
}
