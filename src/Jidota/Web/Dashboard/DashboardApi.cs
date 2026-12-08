using System.Net.Http.Json;
using System.Text.Json;
using Jidota.Jobs;

namespace Jidota.Web.Dashboard;

/// <summary>
/// The routes of the local API the Jobs view calls (ARCHITECTURE.md §6: "the dashboard calls the same routes"; ticket 33): a
/// human action has one code path, whether it comes from the CLI or from the page.
/// </summary>
internal static class DashboardRoutes
{
    /// <summary><c>POST /api/jobs</c> <c>{ "target": … }</c>: <c>jidota run</c>.</summary>
    public const string Run = "/api/jobs";

    public static string Approve(string jobId) => $"/api/jobs/{Uri.EscapeDataString(jobId)}/approve";

    public static string Rework(string jobId) => $"/api/jobs/{Uri.EscapeDataString(jobId)}/rework";

    public static string Cancel(string jobId) => $"/api/jobs/{Uri.EscapeDataString(jobId)}/cancel";
}

/// <summary>The body of <see cref="DashboardRoutes.Run"/>: <c>{ "target": "&lt;ticket or spec issue URL&gt;" }</c>.</summary>
internal sealed record RunBody(string Target);

/// <summary>The body of <see cref="DashboardRoutes.Rework"/>: <c>{ "note": "…" }</c>, the note as the person typed it.</summary>
internal sealed record ReworkBody(string Note);

/// <summary>The answer of the API to one action: its HTTP status (0 when the call got no answer) and its body.</summary>
internal sealed record ApiCallResult(int HttpStatus, ApiResponse Body)
{
    /// <summary>200 done or 202 accepted (§6 Errors).</summary>
    public bool Succeeded => HttpStatus is 200 or 202;
}

/// <summary>
/// The client of the local API the Jobs view acts through (ticket 33), injected into the page so it can be tested with bUnit
/// against a fake that records the routes called.
/// </summary>
internal interface ILocalApiClient
{
    /// <summary>POSTs <paramref name="body"/> (or nothing) to <paramref name="path"/>, one of <see cref="DashboardRoutes"/>.</summary>
    Task<ApiCallResult> PostAsync(string path, object? body = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// The local API of the instance the page is served by, called over HTTP on <c>127.0.0.1</c>, with the token of this start in
/// the header the CLI sends it in (<see cref="LocalApi.TokenHeader"/>): the same routes, the same token check, the same code.
/// </summary>
internal sealed class LocalApiClient(ApiToken token, JidotaConfig config) : ILocalApiClient, IDisposable
{
    // No time limit, as the CLI's (ticket 32): an action runs to its end in the instance once accepted (ticket 31).
    private readonly HttpClient _http = new()
    {
        BaseAddress = new Uri($"http://127.0.0.1:{config.ApiPort}/"),
        Timeout = Timeout.InfiniteTimeSpan,
    };

    public async Task<ApiCallResult> PostAsync(string path, object? body = null, CancellationToken cancellationToken = default)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path);
        if (token.Text is { } text)
            request.Headers.Add(LocalApi.TokenHeader, text);
        if (body is not null)
            request.Content = JsonContent.Create(body, options: LocalApi.Json);
        try
        {
            using var response = await _http.SendAsync(request, cancellationToken).ConfigureAwait(false);
            var json = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            var answer = TryRead(json) ?? new ApiResponse(LocalApi.Outcome(ActionStatus.Failed), $"HTTP {(int)response.StatusCode} with no readable answer");
            return new ApiCallResult((int)response.StatusCode, answer);
        }
        catch (HttpRequestException e)
        {
            return new ApiCallResult(0, new ApiResponse(LocalApi.Outcome(ActionStatus.Failed), $"the local API did not answer: {e.Message}"));
        }
    }

    private static ApiResponse? TryRead(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<ApiResponse>(json, LocalApi.Json);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public void Dispose() => _http.Dispose();
}
