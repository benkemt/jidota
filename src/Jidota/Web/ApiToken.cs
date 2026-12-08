using System.Security.Cryptography;
using System.Text;
using Jidota.Data;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Jidota.Web;

/// <summary>
/// The token of the local API (ARCHITECTURE.md §6 Local API, §9.1, §9.3; ticket 31): a new random value at each start of the
/// instance, written to <c>&lt;data&gt;/jidota/api.token</c> (owner-only, <see cref="LocalSecrets"/>, ticket 04), where the CLI
/// reads it. Held in memory by the instance, never logged, never put in a response or an error message (Invariant 11).
/// </summary>
internal sealed class ApiToken(LocalSecrets secrets)
{
    private volatile byte[]? _value;
    private volatile string? _text;

    /// <summary>Whether a token was written by this instance: before that, every call is refused.</summary>
    public bool IsSet => _value is not null;

    /// <summary>
    /// The token, for the dashboard's calls to the API of its own instance (ticket 33), which go through the same routes as
    /// the CLI. Only ever put in the token header of such a call: never logged nor rendered (Invariant 11).
    /// </summary>
    public string? Text => _text;

    /// <summary>
    /// Writes a new token to <c>api.token</c> and makes it the only one accepted: the token of the previous start no longer
    /// opens anything.
    /// </summary>
    public void Regenerate()
    {
        var text = secrets.WriteNewApiToken();
        _text = text;
        _value = Encoding.UTF8.GetBytes(text);
    }

    /// <summary>Whether <paramref name="candidate"/> is the token; compared in constant time, so the answer time tells nothing.</summary>
    public bool Matches(string? candidate) =>
        _value is { } value && candidate is not null && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(candidate), value);
}

/// <summary>
/// Writes the token of this start (<see cref="ApiToken.Regenerate"/>): <c>jidota start</c> starts <c>serve</c>, whose start
/// writes it (ticket 32 waits for it). A hosted service registered right after <see cref="Jobs.InstanceService"/>: a second
/// <c>serve</c>, refused the instance lock, stops before it, so it never replaces the token of the instance that runs; and the
/// web server, which starts after every hosted service, never answers before the token exists.
/// </summary>
internal sealed class ApiTokenService(ApiToken token, JidotaPaths paths, ILogger<ApiTokenService> logger) : IHostedService
{
    public Task StartAsync(CancellationToken cancellationToken)
    {
        token.Regenerate();
        // The file, never the value (Invariant 11).
        logger.LogInformation("API token written to {file}", paths.ApiTokenFile);
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// The token check, in front of every route of the instance, the API and the dashboard (§6, §9.2 Cross-site calls). The
/// token comes, in this order of precedence, from:
/// <list type="bullet">
/// <item>the <see cref="LocalApi.TokenHeader"/> header: the CLI (ticket 32);</item>
/// <item>the <see cref="LocalApi.TokenQuery"/> query parameter: the dashboard URL that <c>jidota status</c> gives carries it
/// once; a call it opens gets the token cookie;</item>
/// <item>the <see cref="LocalApi.TokenCookie"/> cookie: every later call of the browser.</item>
/// </list>
/// Missing or wrong: 401, with the <c>unauthorized</c> body, before routing, so an unknown path answers 401 too.
/// </summary>
internal sealed class ApiTokenMiddleware(RequestDelegate next, ApiToken token, ILogger<ApiTokenMiddleware> logger)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var request = context.Request;
        string? fromQuery = null;
        var candidate = request.Headers.TryGetValue(LocalApi.TokenHeader, out var header) ? header.ToString()
            : request.Query.TryGetValue(LocalApi.TokenQuery, out var query) ? fromQuery = query.ToString()
            : request.Cookies[LocalApi.TokenCookie];

        if (!token.Matches(candidate))
        {
            // The path and whether a token came, never the token (Invariant 11).
            logger.LogWarning("API call refused, {reason}: {method} {path}", candidate is null ? "no token" : "wrong token",
                request.Method, request.Path.Value);
            await LocalApi.WriteAsync(context, StatusCodes.Status401Unauthorized, new ApiResponse(LocalApi.Unauthorized,
                candidate is null
                    ? $"missing API token: send the {LocalApi.TokenHeader} header with the content of api.token"
                    : "wrong API token: it changes at each start of jidota, read api.token again")).ConfigureAwait(false);
            return;
        }

        if (fromQuery is not null)
        {
            // HttpOnly: no script of the page reads it. SameSite Strict: no other site's page sends it (§9.2). No expiry: it
            // ends with the browser session, and a new start of jidota makes it wrong anyway. Not Secure: plain HTTP on
            // 127.0.0.1.
            context.Response.Cookies.Append(LocalApi.TokenCookie, fromQuery, new CookieOptions
            {
                HttpOnly = true,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                IsEssential = true,
            });
        }

        await next(context).ConfigureAwait(false);
    }
}
