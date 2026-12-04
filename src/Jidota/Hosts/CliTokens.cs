using System.Text.Json;

namespace Jidota.Hosts;

/// <summary>
/// The tokens of the owner's <c>gh</c> and <c>az</c> sessions, read only so they can be masked (ticket 14,
/// ARCHITECTURE.md §9.3). jidota never uses them itself: <c>gh</c> and <c>az</c> keep using their own
/// sessions (§9.1). A token is never logged: the process runner logs the arguments of a command, never its
/// output (§10.1).
/// </summary>
internal interface ICliTokens
{
    /// <summary><c>gh auth token</c>; <c>null</c> when <c>gh</c> is missing or not signed in.</summary>
    Task<string?> GitHubTokenAsync(CancellationToken cancellationToken = default);

    /// <summary>The access tokens of the signed-in <c>az</c> account; empty when <c>az</c> is missing or not signed in.</summary>
    Task<IReadOnlyList<string>> AzureTokensAsync(CancellationToken cancellationToken = default);
}

internal sealed class CliTokens(IProcessRunner runner) : ICliTokens
{
    /// <summary>
    /// The resource id of Azure DevOps (499b84ac-1321-427f-aa17-267ca6975798, Microsoft's documented id of
    /// the Azure DevOps API). The token <c>az repos</c> sends is for this resource; the default one of
    /// <c>az account get-access-token</c> is for Azure Resource Manager. Both are read: either may show up
    /// in an output, and an account may have one and not the other.
    /// </summary>
    internal const string AzureDevOpsResource = "499b84ac-1321-427f-aa17-267ca6975798";

    /// <summary>
    /// Not given by the architecture. <c>az</c> starts Python and may refresh its token over the network:
    /// 30 s, after which the source is skipped rather than holding the start of a run.
    /// </summary>
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<string?> GitHubTokenAsync(CancellationToken cancellationToken = default)
    {
        var stdout = await RunAsync("gh", ["auth", "token"], cancellationToken).ConfigureAwait(false);
        return string.IsNullOrWhiteSpace(stdout) ? null : stdout.Trim();
    }

    public async Task<IReadOnlyList<string>> AzureTokensAsync(CancellationToken cancellationToken = default)
    {
        string[][] requests =
        [
            ["account", "get-access-token", "--output", "json"],
            ["account", "get-access-token", "--resource", AzureDevOpsResource, "--output", "json"],
        ];
        var outputs = await Task.WhenAll(requests.Select(arguments => RunAsync("az", arguments, cancellationToken))).ConfigureAwait(false);
        return [.. outputs.Select(AccessToken).OfType<string>().Distinct()];
    }

    private static string? AccessToken(string? stdout)
    {
        if (string.IsNullOrWhiteSpace(stdout))
            return null;
        try
        {
            return JsonSerializer.Deserialize<AzAccessToken>(stdout, Json)?.AccessToken is { Length: > 0 } token ? token : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Missing CLI, not signed in, timeout: no token, never an error (ticket 14).
    private async Task<string?> RunAsync(string fileName, string[] arguments, CancellationToken cancellationToken)
    {
        try
        {
            var result = await runner.RunAsync(new ProcessRequest(fileName, arguments) { Timeout = Timeout }, cancellationToken).ConfigureAwait(false);
            return result.Succeeded ? result.Stdout : null;
        }
        catch (ProcessStartException)
        {
            return null;
        }
    }

    private sealed record AzAccessToken(string? AccessToken);
}
