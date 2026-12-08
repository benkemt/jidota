using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Jidota.Data;
using Jidota.Jobs;
using Jidota.Poller;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace Jidota.Web;

/// <summary>
/// The local API of the running instance (ARCHITECTURE.md §6 Local API, Errors, Compatibility; §9.1, §9.2, §9.3; ticket 31),
/// the one the CLI (ticket 32) and the dashboard (ticket 33) both call, so a human action has one code path whichever way it
/// comes:
/// <list type="table">
/// <item><term><c>GET /api/status</c></term><description>pause state, drain stop, open jobs, slots, last poll</description></item>
/// <item><term><c>POST /api/jobs</c> <c>{ "target": "&lt;ticket or spec issue URL&gt;" }</c></term><description><c>jidota run</c></description></item>
/// <item><term><c>POST /api/jobs/{id}/approve</c></term><description><c>jidota approve</c></description></item>
/// <item><term><c>POST /api/jobs/{id}/rework</c> <c>{ "note": "…" }</c></term><description><c>jidota rework</c></description></item>
/// <item><term><c>POST /api/jobs/{id}/cancel</c></term><description><c>jidota cancel</c></description></item>
/// <item><term><c>POST /api/stop</c>, <c>POST /api/resume</c></term><description><c>jidota stop</c>, <c>jidota resume</c></description></item>
/// </list>
/// Listens on <c>127.0.0.1</c> only, on the port of <c>config.json</c>; every route requires the token of <c>api.token</c>
/// (<see cref="ApiTokenMiddleware"/>). Not versioned: its only client is the CLI installed with it (§6 Compatibility).
/// </summary>
/// <remarks>
/// Every answer is an <see cref="ApiResponse"/> (the status, an <see cref="InstanceStatusResponse"/>): its <c>outcome</c> says
/// which case it is, so the CLI maps it to its exit code (ticket 32) without reading the HTTP status:
/// <list type="table">
/// <item><term>200 <c>done</c>, 202 <c>accepted</c></term><description>exit 0</description></item>
/// <item><term>422 <c>human-ticket</c></term><description>exit 2</description></item>
/// <item><term>409 <c>conflict</c></term><description>exit 3: open job, wrong stage, run active</description></item>
/// <item><term>422 <c>not-eligible</c></term><description>exit 4, with the <c>dependencies</c></description></item>
/// <item><term>409 <c>busy</c></term><description>exit 5: touches overlap, or no free slot</description></item>
/// <item><term>401 <c>unauthorized</c></term><description>exit 1: missing or wrong token</description></item>
/// <item><term>404 <c>not-found</c></term><description>exit 1: unknown job or issue</description></item>
/// <item><term>400 or 500 <c>failed</c></term><description>exit 1: any other error, which §6 gives no HTTP status — 400 for a
/// request body the route cannot read, 500 for an action that failed</description></item>
/// </list>
/// </remarks>
internal static class LocalApi
{
    /// <summary>The header the CLI sends the token in.</summary>
    public const string TokenHeader = "X-Jidota-Token";

    /// <summary>The query parameter of the dashboard URL that <c>jidota status</c> gives, read once to set <see cref="TokenCookie"/>.</summary>
    public const string TokenQuery = "token";

    /// <summary>The cookie the browser sends the token back in.</summary>
    public const string TokenCookie = "jidota-token";

    /// <summary>The <c>outcome</c> of a call refused for its token (401).</summary>
    public const string Unauthorized = "unauthorized";

    /// <summary>
    /// camelCase properties, enums in kebab-case as the board writes them (<c>needs-human</c>, <c>not-eligible</c>), no
    /// <c>null</c> property. The CLI reads the answers with the same options.
    /// </summary>
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.KebabCaseLower) },
    };

    /// <summary>The <c>outcome</c> of an action: its <see cref="ActionStatus"/> in kebab-case.</summary>
    public static string Outcome(ActionStatus status) => JsonNamingPolicy.KebabCaseLower.ConvertName(status.ToString());

    // --- host ------------------------------------------------------------------------------------

    /// <summary>
    /// Kestrel on <c>127.0.0.1:&lt;port&gt;</c> and nothing else (§6, §9.2): the address is set in code, which wins over any
    /// <c>urls</c> setting; and <c>UseKestrelCore</c> reads no <c>Kestrel</c> configuration section, so no
    /// <c>appsettings.json</c> or environment variable can add an address.
    /// </summary>
    public static IWebHostBuilder ListenOnLoopback(this IWebHostBuilder web, int port) =>
        web.UseKestrelCore().ConfigureKestrel(options => options.Listen(IPAddress.Loopback, port));

    /// <summary>
    /// The services of the API: routing, the token written at each start (after the instance lock, see
    /// <see cref="ApiTokenService"/>), and <see cref="IInstanceControl"/>. <see cref="IHumanActions"/> is registered with the
    /// human actions (<see cref="JidotaHost"/>).
    /// </summary>
    public static IServiceCollection AddLocalApi(this IServiceCollection services)
    {
        services.AddRouting();
        services.AddSingleton<ApiToken>();
        services.AddHostedService<ApiTokenService>();
        services.AddSingleton<InstanceControl>();
        services.AddSingleton<IInstanceControl>(provider => provider.GetRequiredService<InstanceControl>());
        return services;
    }

    /// <summary>The token check in front of everything, then the routes.</summary>
    public static IApplicationBuilder UseLocalApi(this IApplicationBuilder app)
    {
        app.UseMiddleware<ApiTokenMiddleware>();
        app.UseRouting();
        app.UseEndpoints(endpoints => endpoints.MapLocalApi());
        return app;
    }

    // --- routes ----------------------------------------------------------------------------------

    /// <summary>
    /// The routes. An action is not cancelled when its caller goes away: a cancel or an approve stopped half way would leave
    /// the job between two steps, so the actions run to their end once accepted; only the status read follows the request.
    /// </summary>
    public static IEndpointRouteBuilder MapLocalApi(this IEndpointRouteBuilder endpoints)
    {
        var api = endpoints.MapGroup("/api");

        api.MapGet("/status", async (IInstanceControl instance, HttpContext context) =>
            Results.Json(InstanceStatusResponse.From(await instance.StatusAsync(context.RequestAborted).ConfigureAwait(false)), Json));

        api.MapPost("/jobs", async (HttpContext context, IHumanActions actions) =>
            await ReadStringAsync(context, "target").ConfigureAwait(false) is { } target
                ? Answer(await actions.RunAsync(target, CancellationToken.None).ConfigureAwait(false))
                : BadRequest("""the body must be { "target": "<ticket or spec issue URL>" }"""));

        api.MapPost("/jobs/{id}/approve", async (string id, IHumanActions actions) =>
            Answer(await actions.ApproveAsync(id, CancellationToken.None).ConfigureAwait(false)));

        api.MapPost("/jobs/{id}/rework", async (string id, HttpContext context, IHumanActions actions) =>
            await ReadStringAsync(context, "note").ConfigureAwait(false) is { } note
                ? Answer(await actions.ReworkAsync(id, note, CancellationToken.None).ConfigureAwait(false))
                : BadRequest("""the body must be { "note": "<what the builder must change>" }"""));

        api.MapPost("/jobs/{id}/cancel", async (string id, IHumanActions actions) =>
            Answer(await actions.CancelAsync(id, CancellationToken.None).ConfigureAwait(false)));

        api.MapPost("/stop", (IInstanceControl instance) => Answer(instance.Stop()));

        api.MapPost("/resume", (IInstanceControl instance) => Answer(instance.Resume()));

        return endpoints;
    }

    /// <summary>An action's result with the HTTP status of §6 Errors; <see cref="ActionStatus.Failed"/>, which has none there, is 500.</summary>
    private static IResult Answer(ActionResult result) =>
        Results.Json(ApiResponse.From(result), Json, statusCode: result.HttpStatus ?? StatusCodes.Status500InternalServerError);

    private static IResult BadRequest(string message) =>
        Results.Json(new ApiResponse(Outcome(ActionStatus.Failed), message), Json, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>
    /// The string property <paramref name="name"/> of the JSON object of the body (§9.2: the body is untrusted input, read by
    /// hand, §2.2 Validation); <c>null</c> when the body is not such an object or the value is empty. Its content is checked by
    /// the action itself (a target that is no issue of the Project is 404).
    /// </summary>
    private static async Task<string?> ReadStringAsync(HttpContext context, string name)
    {
        try
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted).ConfigureAwait(false);
            return body.RootElement is { ValueKind: JsonValueKind.Object } root
                   && root.TryGetProperty(name, out var value)
                   && value.ValueKind == JsonValueKind.String
                   && value.GetString() is { } text
                   && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes <paramref name="body"/> outside a route (the token check).</summary>
    public static Task WriteAsync(HttpContext context, int statusCode, ApiResponse body)
    {
        context.Response.StatusCode = statusCode;
        return context.Response.WriteAsJsonAsync(body, Json, context.RequestAborted);
    }
}

// --- bodies ---------------------------------------------------------------------------------------

/// <summary>The answer to an action, or to a refused call: which case it is (<see cref="LocalApi"/>), and a message for the person.</summary>
/// <param name="Outcome">An <see cref="ActionStatus"/> in kebab-case, or <see cref="LocalApi.Unauthorized"/>.</param>
internal sealed record ApiResponse(string Outcome, string Message)
{
    /// <summary>The job acted on, as it is after the action; for <c>run</c>, the job started.</summary>
    public JobResponse? Job { get; init; }

    /// <summary>For <c>not-eligible</c>: every dependency and its Status.</summary>
    public IReadOnlyList<DependencyStatus>? Dependencies { get; init; }

    /// <summary>For <c>run</c> of a spec: the decision for each of its tickets.</summary>
    public IReadOnlyList<DecisionResponse>? Decisions { get; init; }

    /// <summary>For <c>cancel</c>: what was not undone and why.</summary>
    public IReadOnlyList<string>? Kept { get; init; }

    public static ApiResponse From(ActionResult result) => new(LocalApi.Outcome(result.Status), result.Message)
    {
        Job = result.Job is { } job ? JobResponse.From(job) : null,
        Dependencies = result.Dependencies.Count > 0 ? result.Dependencies : null,
        Decisions = result.Decisions.Count > 0 ? [.. result.Decisions.Select(DecisionResponse.From)] : null,
        Kept = result.Kept.Count > 0 ? result.Kept : null,
    };
}

/// <summary>A job as the API shows it: what a person needs to act on it, not its diff nor its files.</summary>
internal sealed record JobResponse(
    string Id,
    string TicketUrl,
    string TicketId,
    string? Key,
    string Title,
    string SpecUrl,
    string SpecTitle,
    string CodeRepository,
    string Branch,
    JobStage Stage,
    int Round,
    string? Reason)
{
    public static JobResponse From(Job job) => new(job.Id, job.TicketUrl, job.TicketId, job.Key, job.Title, job.SpecUrl, job.SpecTitle,
        job.CodeRepository, job.Branch, job.Stage, job.Round, job.Reason);
}

/// <summary>The decision for one ticket of a spec: the kind of <see cref="SchedulerDecision"/> in kebab-case, and the job started.</summary>
internal sealed record DecisionResponse(string Ticket, string Decision, string? JobId)
{
    public static DecisionResponse From(SchedulerDecision decision) =>
        new(decision.Ticket, JsonNamingPolicy.KebabCaseLower.ConvertName(decision.GetType().Name),
            (decision as SchedulerDecision.Started)?.Job.Id);
}

/// <summary>
/// <c>GET /api/status</c>: the instance state — <c>running</c> or <c>paused</c>, with the reason (<c>quota</c>, <c>auth</c>)
/// and, for a quota pause, the resume time (ticket 28) — whether it is stopping, the last quota warning, the open jobs, the
/// slots and the last poll. The pause fields are written even when empty, so a reader sees <c>"paused": null</c>.
/// </summary>
internal sealed record InstanceStatusResponse(
    string State,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] PauseReason? Paused,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] DateTimeOffset? ResumesAt,
    bool Stopping,
    QuotaWarning? Warning,
    double? WarningThreshold,
    SlotsResponse Slots,
    IReadOnlyList<JobResponse> Jobs,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.Never)] PollResult? LastPoll)
{
    public static InstanceStatusResponse From(InstanceStatus status) => new(
        status.Pause.Paused is null ? "running" : "paused",
        status.Pause.Paused,
        status.Pause.ResumesAt,
        status.Stopping,
        status.Pause.Warning,
        status.Pause.Threshold,
        new SlotsResponse(status.RunningJobs, status.ParallelJobs, Math.Max(0, status.ParallelJobs - status.RunningJobs)),
        [.. status.Jobs.Select(JobResponse.From)],
        status.LastPoll);
}

/// <summary>The running jobs against the parallel-jobs limit (§7.4), as <c>running 2 / 3</c>.</summary>
internal sealed record SlotsResponse(int Running, int Limit, int Free);
