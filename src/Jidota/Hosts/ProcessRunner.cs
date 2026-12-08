using System.Diagnostics;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Jidota.Hosts;

/// <summary>One external command: an executable and its arguments, never a shell string.</summary>
internal sealed record ProcessRequest(string FileName, IReadOnlyList<string> Arguments)
{
    public string? WorkingDirectory { get; init; }

    /// <summary>Variables set for the child; a <c>null</c> value removes the variable.</summary>
    public IReadOnlyDictionary<string, string?>? Environment { get; init; }

    /// <summary>Past it the whole process tree is killed; <c>null</c> waits without limit.</summary>
    public TimeSpan? Timeout { get; init; }

    /// <summary>
    /// When set, standard output is read line by line and each line is given to it as it arrives, in
    /// order, one at a time (the <c>claude -p</c> launcher of ticket 18 records each <c>stream-json</c>
    /// line at once); <see cref="ProcessResult.Stdout"/> is then empty. A line it throws on kills the
    /// process tree, and the exception comes out of <see cref="IProcessRunner.RunAsync"/>.
    /// </summary>
    public Func<string, Task>? OnStdoutLine { get; init; }
}

/// <summary>What a command left: exit code, standard output and error, and whether it was killed on timeout.</summary>
internal sealed record ProcessResult(int ExitCode, string Stdout, string Stderr, bool TimedOut = false)
{
    public bool Succeeded => ExitCode == 0 && !TimedOut;
}

/// <summary>An executable that cannot be started: not on <c>PATH</c>, or a batch file.</summary>
internal sealed class ProcessStartException(string message) : Exception(message);

/// <summary>
/// Starts every external CLI (<c>git</c>, <c>gh</c>, <c>az</c>, <c>docker</c>) — ARCHITECTURE.md §2, §2.2
/// Processes. The only way the code starts a process, the <c>claude</c> runs of ticket 18 included
/// (<see cref="ProcessRequest.OnStdoutLine"/>), but the instance itself, which <c>jidota start</c> leaves running
/// (<see cref="DetachedProcess"/>, ticket 32).
/// </summary>
internal interface IProcessRunner
{
    /// <summary>
    /// Runs the command to its end, or kills its whole tree on timeout (<see cref="ProcessResult.TimedOut"/>)
    /// or on <paramref name="cancellationToken"/> (then <see cref="OperationCanceledException"/>).
    /// </summary>
    Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default);
}

internal sealed class ProcessRunner(ILogger<ProcessRunner> logger) : IProcessRunner
{
    // Once the process has exited, how long to wait for its output pipes to close before keeping
    // what was read: a descendant that left the tree (a credential helper, a daemon) may hold them.
    private static readonly TimeSpan DrainAfterExit = TimeSpan.FromSeconds(5);

    public async Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        var executable = ExecutableLookup.Resolve(request.FileName);
        var info = new ProcessStartInfo(executable.Path)
        {
            // An argument list, never a shell: values from tickets never reach a shell (§9.2).
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            CreateNoWindow = true,
            WorkingDirectory = request.WorkingDirectory ?? "",
        };
        foreach (var argument in executable.LeadingArguments.Concat(request.Arguments))
            info.ArgumentList.Add(argument);
        foreach (var (name, value) in executable.Environment)
            info.Environment[name] = value;
        foreach (var (name, value) in request.Environment ?? new Dictionary<string, string?>())
        {
            if (value is null)
                info.Environment.Remove(name);
            else
                info.Environment[name] = value;
        }

        // Arguments only, never the output (§10.1, ticket 03).
        logger.LogCommand(request.FileName, request.Arguments);

        using var process = new Process { StartInfo = info };
        process.Start();
        // Nothing is typed into a CLI: a command that would prompt reads end of input instead of waiting.
        process.StandardInput.Close();
        var stdout = request.OnStdoutLine is { } onLine ? (IOutputCopy)new LineCopy(process.StandardOutput, onLine) : new StreamCopy(process.StandardOutput);
        var stderr = new StreamCopy(process.StandardError);

        using var timeout = new CancellationTokenSource(request.Timeout ?? System.Threading.Timeout.InfiniteTimeSpan);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken, stdout.Failed);
        var (timedOut, cancelled) = (false, false);
        try
        {
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancelled = cancellationToken.IsCancellationRequested;
            timedOut = !cancelled && !stdout.Failed.IsCancellationRequested;
        }

        await Task.WhenAny(Task.WhenAll(stdout.Completion, stderr.Completion), Task.Delay(DrainAfterExit, CancellationToken.None)).ConfigureAwait(false);
        // Every line read so far is handed over before returning, a cancelled run included: nothing calls
        // the consumer once this returns or throws. A failure of the consumer comes out here.
        await stdout.EndAsync().ConfigureAwait(false);
        if (cancelled)
            cancellationToken.ThrowIfCancellationRequested();
        return new ProcessResult(process.ExitCode, stdout.Text, stderr.Text, timedOut);
    }

    private static void KillTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException)
        {
            // Exited between the timeout and the kill.
        }
    }

    private interface IOutputCopy
    {
        /// <summary>The stream was read to its end.</summary>
        Task Completion { get; }

        /// <summary>Cancelled when the consumer of the lines failed: the process tree is then killed.</summary>
        CancellationToken Failed { get; }

        string Text { get; }

        /// <summary>Stops taking lines and waits for those already read to be handed over.</summary>
        Task EndAsync();
    }

    // Reads a stream to its end into a buffer that can be read at any time.
    private sealed class StreamCopy : IOutputCopy
    {
        private readonly StringBuilder _text = new();

        public StreamCopy(StreamReader reader) => Completion = CopyAsync(reader);

        public Task Completion { get; }

        public CancellationToken Failed => CancellationToken.None;

        public string Text
        {
            get
            {
                lock (_text)
                    return _text.ToString();
            }
        }

        public Task EndAsync() => Task.CompletedTask;

        private async Task CopyAsync(StreamReader reader)
        {
            var buffer = new char[4096];
            int read;
            while ((read = await reader.ReadAsync(buffer).ConfigureAwait(false)) > 0)
            {
                lock (_text)
                    _text.Append(buffer, 0, read);
            }
        }
    }

    // Reads a stream line by line and hands each line to the consumer in order. Reading and handing over
    // are apart: a descendant that keeps the pipe open after the exit cannot hold the lines already read,
    // and a slow consumer does not stop the reading.
    private sealed class LineCopy : IOutputCopy
    {
        private readonly System.Threading.Channels.Channel<string> _lines =
            System.Threading.Channels.Channel.CreateUnbounded<string>(new() { SingleReader = true, SingleWriter = true });
        private readonly CancellationTokenSource _failed = new();
        private readonly Task _handOver;

        public LineCopy(StreamReader reader, Func<string, Task> onLine)
        {
            Completion = ReadAsync(reader);
            _handOver = HandOverAsync(onLine);
        }

        public Task Completion { get; }

        public CancellationToken Failed => _failed.Token;

        public string Text => "";

        public Task EndAsync()
        {
            _lines.Writer.TryComplete();
            return _handOver;
        }

        private async Task ReadAsync(StreamReader reader)
        {
            try
            {
                while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
                {
                    // Refused once the run is over: the line came after the drain and is dropped.
                    if (!_lines.Writer.TryWrite(line))
                        return;
                }
            }
            finally
            {
                _lines.Writer.TryComplete();
            }
        }

        private async Task HandOverAsync(Func<string, Task> onLine)
        {
            try
            {
                await foreach (var line in _lines.Reader.ReadAllAsync().ConfigureAwait(false))
                    await onLine(line).ConfigureAwait(false);
            }
            catch
            {
                // Lines read after this one are not handed over; the run is stopped.
                _lines.Writer.TryComplete();
                await _failed.CancelAsync().ConfigureAwait(false);
                throw;
            }
        }
    }
}

/// <summary>The program to start for a command name, with the arguments and variables it needs first.</summary>
internal sealed record ResolvedExecutable(string Path, IReadOnlyList<string> LeadingArguments, IReadOnlyDictionary<string, string> Environment);

/// <summary>Finds an executable on <c>PATH</c>, as a shell would, without starting one.</summary>
internal static class ExecutableLookup
{
    public static ResolvedExecutable Resolve(string name)
    {
        var path = Path.IsPathRooted(name) || name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar)
            ? (File.Exists(name) ? Path.GetFullPath(name) : null)
            : FindOnPath(name);
        if (path is null)
            throw new ProcessStartException($"'{name}' not found on PATH");

        var extension = Path.GetExtension(path);
        if (!OperatingSystem.IsWindows() || !(extension.Equals(".cmd", StringComparison.OrdinalIgnoreCase)
                                              || extension.Equals(".bat", StringComparison.OrdinalIgnoreCase)))
            return new ResolvedExecutable(path, [], new Dictionary<string, string>());

        // Windows starts a .cmd or .bat through cmd.exe, which parses the arguments again: a ticket
        // title holding " & … would run as a command. jidota never starts a shell (§9.2). The Azure
        // CLI is az.cmd on Windows: what it runs is started directly instead, as az.cmd does it
        // ("%~dp0\..\python.exe" -IBm azure.cli %*, with AZ_INSTALLER=MSI).
        if (Path.GetFileName(path).Equals("az.cmd", StringComparison.OrdinalIgnoreCase)
            && Path.GetFullPath(Path.Combine(Path.GetDirectoryName(path)!, "..", "python.exe")) is var python
            && File.Exists(python))
            return new ResolvedExecutable(python, ["-IBm", "azure.cli"], new Dictionary<string, string> { ["AZ_INSTALLER"] = "MSI" });

        throw new ProcessStartException($"'{name}' is the batch file {path}, which runs through cmd.exe: jidota does not start a shell");
    }

    private static string? FindOnPath(string name)
    {
        var folders = (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Windows runs a name with no extension through PATHEXT, in order, as cmd.exe does; a file
        // with no extension (az's bash script next to az.cmd) is not an executable there.
        string[] candidates = OperatingSystem.IsWindows() && !Path.HasExtension(name)
            ? [.. (Environment.GetEnvironmentVariable("PATHEXT") ?? ".COM;.EXE;.BAT;.CMD")
                .Split(';', StringSplitOptions.RemoveEmptyEntries)
                .Select(extension => name + extension.ToLowerInvariant())]
            : [name];

        foreach (var folder in folders)
        {
            foreach (var candidate in candidates)
            {
                var path = Path.Combine(folder, candidate);
                if (File.Exists(path) && (OperatingSystem.IsWindows() || IsExecutable(path)))
                    return path;
            }
        }
        return null;
    }

    [System.Runtime.Versioning.UnsupportedOSPlatform("windows")]
    private static bool IsExecutable(string path) =>
        (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
}
