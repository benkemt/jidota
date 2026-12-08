using System.CommandLine;
using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text.Json;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Poller;
using Jidota.Web;

namespace Jidota.Cli;

/// <summary>Where a command reads and writes: the data folder, and the terminal.</summary>
internal sealed record CommandIo(JidotaPaths Paths, TextWriter Output, TextWriter Error);

/// <summary>
/// The commands that start, stop and drive the running instance from a terminal (ARCHITECTURE.md §6 Commands, Errors;
/// ticket 32). The job commands and <c>stop</c>, <c>resume</c> call the local API of the instance (ticket 31): the same code
/// path as the dashboard; <c>start</c> and <c>status</c> work with no instance running; <c>clean</c> runs in-process
/// (<see cref="CleanCommand"/>).
/// <para>
/// A command that succeeds writes its message on stdout; any other answer, on stderr. The exit code comes from the
/// <c>outcome</c> of the answer (<see cref="ExitCodes"/>).
/// </para>
/// </summary>
internal static class InstanceCommands
{
    /// <summary>How long <c>status</c> waits for the instance, and how long each probe of <c>start</c> waits.</summary>
    private static readonly TimeSpan StatusTimeout = TimeSpan.FromSeconds(30);

    // On Windows a refused connection to 127.0.0.1 takes about 2 s (the SYN is sent again): a probe waits longer than that.
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(5);

    private static readonly TimeSpan ProbeInterval = TimeSpan.FromMilliseconds(200);

    /// <param name="paths">The data folder; <see cref="JidotaPaths.Default"/> but in tests.</param>
    public static IEnumerable<Command> Create(Func<JidotaPaths> paths)
    {
        yield return Define(new Command("start",
            "Start jidota in the background and give the terminal back. The instance polls the Project, runs the jobs and serves " +
            "the dashboard until `jidota stop`."), paths, (_, io, ct) => StartAsync(io, ct));

        yield return Define(new Command("stop",
            "Stop jidota: no new job nor run starts, each run in progress finishes, then the instance exits. Jobs carry on at " +
            "the next start."), paths, (_, io, ct) => ActAsync(io, "api/stop", null, ct));

        yield return Define(new Command("status",
            "Whether jidota runs, whether it is paused, its running jobs and free slots, its last poll, and the dashboard URL."),
            paths, (_, io, ct) => StatusAsync(io, ct));

        yield return Define(new Command("resume",
            "End a pause on quota or auth (after a new claude sign-in for auth)."), paths, (_, io, ct) => ActAsync(io, "api/resume", null, ct));

        var target = new Argument<string>("ticket | spec") { Description = "The issue URL of the ticket or the spec, as in the Project." };
        yield return Define(new Command("run",
            "Start now what the poller would start: the ticket, or each ticket of the spec, that is Ready with its dependencies " +
            "Done, within the touches and the free slots.") { target },
            paths, (parse, io, ct) => ActAsync(io, "api/jobs", new { target = parse.GetValue(target) }, ct));

        var approveJob = JobArgument();
        yield return Define(new Command("approve", "Approve a needs-human job: its draft PR is opened or updated.") { approveJob },
            paths, (parse, io, ct) => ActAsync(io, JobPath(parse.GetValue(approveJob)!, "approve"), null, ct));

        var reworkJob = JobArgument();
        var note = new Argument<string>("note") { Description = "What the builder must change, in one argument (quote it)." };
        yield return Define(new Command("rework", "Send a needs-human, blocked or pr job back to the builder with a note.") { reworkJob, note },
            paths, (parse, io, ct) => ActAsync(io, JobPath(parse.GetValue(reworkJob)!, "rework"), new { note = parse.GetValue(note) }, ct));

        var cancelJob = JobArgument();
        yield return Define(new Command("cancel",
            "Cancel a job: its run is stopped, its draft PR closed, its worktree removed unless it has uncommitted changes; its " +
            "branch is kept.") { cancelJob },
            paths, (parse, io, ct) => ActAsync(io, JobPath(parse.GetValue(cancelJob)!, "cancel"), null, ct));
    }

    private static Argument<string> JobArgument() => new("job") { Description = "The job id, as `jidota status` and the dashboard show it." };

    private static string JobPath(string jobId, string action) => $"api/jobs/{Uri.EscapeDataString(jobId)}/{action}";

    /// <summary>
    /// The action of <paramref name="command"/>, and the errors every command ends the same way: a missing configuration and
    /// a failed call exit 1, no running instance exits 6, each with its message on stderr.
    /// </summary>
    internal static Command Define(Command command, Func<JidotaPaths> paths, Func<ParseResult, CommandIo, CancellationToken, Task<int>> run)
    {
        command.SetAction(async (parseResult, cancellationToken) =>
        {
            var io = new CommandIo(paths(), parseResult.InvocationConfiguration.Output, parseResult.InvocationConfiguration.Error);
            try
            {
                return await run(parseResult, io, cancellationToken).ConfigureAwait(false);
            }
            catch (ConfigurationException e)
            {
                await io.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
                return ExitCodes.Error;
            }
            catch (NoInstanceException e)
            {
                await io.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
                return ExitCodes.NoInstance;
            }
            catch (InstanceCallException e)
            {
                await io.Error.WriteLineAsync(e.Message).ConfigureAwait(false);
                return ExitCodes.Error;
            }
        });
        return command;
    }

    // --- the actions: stop, resume, run, approve, rework, cancel -----------------------------------------------------------

    private static async Task<int> ActAsync(CommandIo io, string path, object? body, CancellationToken cancellationToken)
    {
        using var client = new InstanceClient(io.Paths, JidotaConfig.Load(io.Paths));
        var reply = await client.SendAsync(HttpMethod.Post, path, body, cancellationToken: cancellationToken).ConfigureAwait(false);
        var answer = reply.Read<ApiResponse>(client.Address);
        var code = ExitCodes.Of(answer.Outcome);
        await WriteAsync(code == ExitCodes.Ok ? io.Output : io.Error, answer).ConfigureAwait(false);
        return code;
    }

    /// <summary>The message, then what the answer carries: the dependencies of a ticket not eligible, the decision for each
    /// ticket of a spec, what a cancel did not undo.</summary>
    internal static async Task WriteAsync(TextWriter writer, ApiResponse answer)
    {
        await writer.WriteLineAsync(answer.Message).ConfigureAwait(false);
        foreach (var dependency in answer.Dependencies ?? [])
            await writer.WriteLineAsync($"  {dependency.DependsOn}: {dependency.Status ?? "no Status"} ({dependency.Ticket})").ConfigureAwait(false);
        foreach (var decision in answer.Decisions ?? [])
            await writer.WriteLineAsync($"  {decision.Ticket}: {decision.Decision}{(decision.JobId is { } job ? $", job {job}" : "")}").ConfigureAwait(false);
        foreach (var kept in answer.Kept ?? [])
            await writer.WriteLineAsync($"  kept: {kept}").ConfigureAwait(false);
    }

    // --- status ------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Needs no running instance: with none, says so and exits 0. With one: its state (running, paused, stopping), the running
    /// jobs against the limit, the last poll, and the dashboard URL with the token (§6 Local API: it carries it once and sets
    /// the cookie).
    /// </summary>
    private static async Task<int> StatusAsync(CommandIo io, CancellationToken cancellationToken)
    {
        using var client = new InstanceClient(io.Paths, JidotaConfig.Load(io.Paths));
        var token = client.ReadToken();
        var reply = token is null ? null
            : await client.SendAsync(HttpMethod.Get, "api/status", token, timeout: StatusTimeout, cancellationToken: cancellationToken).ConfigureAwait(false);
        if (reply is null)
        {
            await io.Output.WriteLineAsync("jidota: not running (start it with `jidota start`)").ConfigureAwait(false);
            return ExitCodes.Ok;
        }
        if (reply.Status != HttpStatusCode.OK)
        {
            var refused = reply.Read<ApiResponse>(client.Address);
            await io.Error.WriteLineAsync(refused.Message).ConfigureAwait(false);
            return ExitCodes.Of(refused.Outcome);
        }

        await WriteStatusAsync(io.Output, reply.Read<InstanceStatusResponse>(client.Address), client.DashboardUrl(token!)).ConfigureAwait(false);
        return ExitCodes.Ok;
    }

    internal static async Task WriteStatusAsync(TextWriter output, InstanceStatusResponse status, string dashboardUrl)
    {
        await output.WriteLineAsync("jidota: running").ConfigureAwait(false);
        await output.WriteLineAsync(status.Paused switch
        {
            null => "paused: no",
            PauseReason.Quota => $"paused: quota, resumes on its own at {Time(status.ResumesAt)}",
            PauseReason.Auth => "paused: auth, sign in to claude again, then `jidota resume`",
            var other => $"paused: {other}",
        }).ConfigureAwait(false);
        if (status.Warning is { } warning)
            await output.WriteLineAsync(
                $"quota warning: {(warning.Utilization is { } used ? $"{used:P0} used" : "near the limit")} at {Time(warning.At)}" +
                (warning.Holds ? ", above the threshold: no new run starts" : "")).ConfigureAwait(false);
        if (status.Stopping)
            await output.WriteLineAsync("stopping: no new job nor run starts; jidota exits once the runs in progress have finished").ConfigureAwait(false);

        var running = status.Jobs.Where(job => SchedulerRules.Running.Contains(job.Stage)).ToList();
        await output.WriteLineAsync($"running jobs: {status.Slots.Running} / {status.Slots.Limit}, free slots: {status.Slots.Free}").ConfigureAwait(false);
        foreach (var job in running)
            await output.WriteLineAsync($"  {job.Id}  {JsonNamingPolicy.KebabCaseLower.ConvertName(job.Stage.ToString())}  round {job.Round}  {job.Title}").ConfigureAwait(false);

        await output.WriteLineAsync(status.LastPoll switch
        {
            null => "last poll: none yet",
            { Skipped: true } poll => $"last poll: {Time(poll.At)}, skipped: the Project could not be read",
            var poll => $"last poll: {Time(poll.At)}, {poll.TicketsSeen} ticket(s) seen, {poll.JobsStarted} job(s) started",
        }).ConfigureAwait(false);
        await output.WriteLineAsync($"dashboard: {dashboardUrl}").ConfigureAwait(false);
    }

    private static string Time(DateTimeOffset? time) =>
        time is { } t ? t.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) : "an unknown time";

    // --- start -------------------------------------------------------------------------------------------------------------

    /// <summary>
    /// Starts the same executable with the internal <c>serve</c> command, detached (<see cref="DetachedProcess"/>,
    /// <see cref="Detach"/>), and waits until it answers with the token its start wrote (ticket 31: written after the
    /// instance lock is taken, before the API listens) — or until it exits, when its error is shown. Then gives the terminal
    /// back; the instance keeps running.
    /// </summary>
    private static async Task<int> StartAsync(CommandIo io, CancellationToken cancellationToken)
    {
        var config = JidotaConfig.Load(io.Paths);
        using var client = new InstanceClient(io.Paths, config);

        // An instance already there: serve would be refused the instance lock (§7.4) or the port. A jidota answer, even a
        // refusal (a token of another start), says which; anything else holds the port.
        if (await client.SendAsync(HttpMethod.Get, "api/status", client.ReadToken(), timeout: StatusTimeout, cancellationToken: cancellationToken).ConfigureAwait(false) is { } answer)
        {
            await io.Error.WriteLineAsync(answer.Status == HttpStatusCode.OK || IsJidotaAnswer(answer)
                ? $"jidota is already running on {client.Address}: `jidota status` shows it"
                : $"{client.Address} is already in use: stop what listens there, or change apiPort in {io.Paths.ConfigFile}").ConfigureAwait(false);
            return ExitCodes.Error;
        }

        var (fileName, arguments) = Self(ServeCommand.Name);
        Directory.CreateDirectory(io.Paths.Root);
        using var instance = DetachedProcess.Start(fileName, arguments, io.Paths.Root);
        while (true)
        {
            if (instance.HasExited)
            {
                var errors = (await instance.Errors.ConfigureAwait(false)).Trim();
                await io.Error.WriteLineAsync($"jidota did not start: {(errors.Length > 0 ? errors : $"serve exited with code {instance.ExitCode}")} " +
                    $"(log files in {io.Paths.LogsFolder})").ConfigureAwait(false);
                return ExitCodes.Error;
            }
            if (await ReadyAsync(client, cancellationToken).ConfigureAwait(false))
            {
                await io.Output.WriteLineAsync($"jidota started (process {instance.Id}) on {client.Address}: `jidota status` gives the dashboard URL").ConfigureAwait(false);
                return ExitCodes.Ok;
            }
            await Task.Delay(ProbeInterval, cancellationToken).ConfigureAwait(false);
        }
    }

    private static bool IsJidotaAnswer(ApiReply reply)
    {
        try
        {
            return JsonSerializer.Deserialize<ApiResponse>(reply.Body, LocalApi.Json) is { Outcome: not null };
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>Whether the instance answers with the token in <c>api.token</c>: the one of this start, once it listens.</summary>
    private static async Task<bool> ReadyAsync(InstanceClient client, CancellationToken cancellationToken)
    {
        try
        {
            // The token of an earlier start until this one writes its own: refused, or nothing listens yet.
            return client.ReadToken() is { } token
                   && await client.SendAsync(HttpMethod.Get, "api/status", token, timeout: ProbeTimeout, cancellationToken: cancellationToken).ConfigureAwait(false)
                       is { Status: HttpStatusCode.OK };
        }
        catch (InstanceCallException)
        {
            // The token file being written, or a probe that timed out while the instance starts: the next probe tells.
            return false;
        }
    }

    /// <summary>
    /// The running jidota with <paramref name="arguments"/> (§6: "starts the same executable"): the tool's own executable, or,
    /// when the host is <c>dotnet</c> (<c>dotnet jidota.dll</c>, <c>dotnet run</c>), <c>dotnet</c> with the jidota assembly.
    /// </summary>
    internal static (string FileName, string[] Arguments) Self(params string[] arguments)
    {
        var path = Environment.ProcessPath ?? throw new InstanceCallException("the path of the jidota executable is unknown");
        return Path.GetFileNameWithoutExtension(path).Equals("dotnet", StringComparison.OrdinalIgnoreCase)
            ? (path, [Assembly.GetEntryAssembly()!.Location, .. arguments])
            : (path, arguments);
    }
}
