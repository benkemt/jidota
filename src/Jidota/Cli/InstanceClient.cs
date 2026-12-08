using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Jidota.Data;
using Jidota.Jobs;
using Jidota.Web;

namespace Jidota.Cli;

/// <summary>
/// The exit codes of the <c>jidota</c> commands (ARCHITECTURE.md §6 Errors; ticket 32). 0 to 5 keep the meaning they have in
/// <c>factory.py</c>; 6 is new.
/// </summary>
internal static class ExitCodes
{
    public const int Ok = 0;

    /// <summary>Any error, message on stderr; a missing or wrong token (401) and an unknown job or issue (404) included.</summary>
    public const int Error = 1;

    /// <summary>A command that needs a running instance finds none (§6 Commands).</summary>
    public const int NoInstance = 6;

    private static readonly Dictionary<string, int> ByOutcome =
        Enum.GetValues<ActionStatus>().ToDictionary(LocalApi.Outcome, status => new ActionResult(status, "").ExitCode);

    /// <summary>
    /// The exit code of an answer of the local API, from its <c>outcome</c> (ticket 31), never from the HTTP status: the
    /// exit code of each <see cref="ActionStatus"/> (<see cref="ActionResult.ExitCode"/>, the one table of §6), and 1 for
    /// <c>unauthorized</c> and any outcome this version does not know.
    /// </summary>
    public static int Of(string? outcome) => outcome is not null && ByOutcome.TryGetValue(outcome, out var code) ? code : Error;
}

/// <summary>A command that needs a running instance found none: no token written yet, or nothing listening on the port.</summary>
internal sealed class NoInstanceException(string message) : Exception(message);

/// <summary>A call to the instance that failed other than with an answer of the API; the message says what happened.</summary>
internal sealed class InstanceCallException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>An answer of the local API: its HTTP status and its body as the API wrote it.</summary>
internal sealed record ApiReply(HttpStatusCode Status, string Body)
{
    /// <summary>The body as <typeparamref name="T"/>; a body that is not one says the port is not jidota's API.</summary>
    public T Read<T>(Uri address)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(Body, LocalApi.Json)
                   ?? throw new JsonException("empty body");
        }
        catch (JsonException e)
        {
            throw new InstanceCallException($"{address} answered {(int)Status} with no jidota answer: is another program on this port?", e);
        }
    }
}

/// <summary>
/// The CLI side of the local API (ARCHITECTURE.md §6 Local API; tickets 31, 32): <c>http://127.0.0.1:&lt;port of config.json&gt;</c>,
/// with the token of <c>api.token</c> in the <see cref="LocalApi.TokenHeader"/> header. The token is read at each call: a
/// new start of the instance writes a new one.
/// </summary>
internal sealed class InstanceClient(JidotaPaths paths, JidotaConfig config) : IDisposable
{
    // No time limit by default: an action runs to its end in the instance whatever the CLI does (ticket 31), and the CLI
    // waits for its answer; Ctrl+C gives the terminal back. The status and the start probes set their own.
    private readonly HttpClient _http = new() { Timeout = Timeout.InfiniteTimeSpan };

    public Uri Address { get; } = new($"http://127.0.0.1:{config.ApiPort}/");

    /// <summary>The token of the last start, or <c>null</c> when no instance was ever started.</summary>
    public string? ReadToken()
    {
        try
        {
            return new LocalSecrets(paths).ReadApiToken();
        }
        catch (Exception e) when (e is IOException or CryptographicException or UnauthorizedAccessException)
        {
            // Never the content (Invariant 11): the file and the cause only.
            throw new InstanceCallException($"cannot read {paths.ApiTokenFile}: {e.Message}", e);
        }
    }

    /// <summary>
    /// The dashboard URL that carries the token once (§6 Local API, ticket 31): the browser gets the token cookie at the first
    /// page, and every later call sends it.
    /// </summary>
    public string DashboardUrl(string token) => $"{Address}?{LocalApi.TokenQuery}={Uri.EscapeDataString(token)}";

    /// <summary>
    /// Sends one call to the instance, with the token. <see cref="NoInstanceException"/> when there is no instance to call;
    /// <see cref="InstanceCallException"/> when the call fails without an answer.
    /// </summary>
    public async Task<ApiReply> SendAsync(HttpMethod method, string path, object? body = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        var token = ReadToken()
            ?? throw new NoInstanceException($"jidota is not running (no API token at {paths.ApiTokenFile}): start it with `jidota start`");
        return await SendAsync(method, path, token, body, timeout, cancellationToken).ConfigureAwait(false)
            ?? throw new NoInstanceException($"jidota is not running (nothing listens on {Address}): start it with `jidota start`");
    }

    /// <summary>One call with <paramref name="token"/>; <c>null</c> when nothing listens on the port.</summary>
    public async Task<ApiReply?> SendAsync(HttpMethod method, string path, string? token, object? body = null, TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(method, new Uri(Address, path));
        if (token is not null)
            request.Headers.Add(LocalApi.TokenHeader, token);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: LocalApi.Json);

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        if (timeout is { } after)
            limit.CancelAfter(after);
        try
        {
            using var response = await _http.SendAsync(request, limit.Token).ConfigureAwait(false);
            return new ApiReply(response.StatusCode, await response.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false));
        }
        catch (HttpRequestException e) when (e.HttpRequestError == HttpRequestError.ConnectionError)
        {
            // Connection refused on 127.0.0.1: no process listens on the port.
            return null;
        }
        catch (HttpRequestException e)
        {
            throw new InstanceCallException($"the call to {Address} failed: {e.Message}", e);
        }
        catch (OperationCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new InstanceCallException($"{Address} did not answer within {timeout?.TotalSeconds:0} s", e);
        }
    }

    public void Dispose() => _http.Dispose();
}
