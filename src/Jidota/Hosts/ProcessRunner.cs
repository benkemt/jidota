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
/// Processes. The only way the code starts a process, outside the <c>claude</c> launcher of ticket 18.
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
        var stdout = new StreamCopy(process.StandardOutput);
        var stderr = new StreamCopy(process.StandardError);

        using var timeout = new CancellationTokenSource(request.Timeout ?? System.Threading.Timeout.InfiniteTimeSpan);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, cancellationToken);
        var timedOut = false;
        try
        {
            await process.WaitForExitAsync(stop.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            KillTree(process);
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            timedOut = true;
        }

        await Task.WhenAny(Task.WhenAll(stdout.Completion, stderr.Completion), Task.Delay(DrainAfterExit, CancellationToken.None)).ConfigureAwait(false);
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

    // Reads a stream to its end into a buffer that can be read at any time.
    private sealed class StreamCopy
    {
        private readonly StringBuilder _text = new();

        public StreamCopy(StreamReader reader) => Completion = CopyAsync(reader);

        public Task Completion { get; }

        public string Text
        {
            get
            {
                lock (_text)
                    return _text.ToString();
            }
        }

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
