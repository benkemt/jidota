using System.Diagnostics;
using System.Text;

namespace Jidota.Hosts;

/// <summary>
/// The instance started by <c>jidota start</c> (ARCHITECTURE.md §6 Commands, §9.1; ticket 32): the same executable with the
/// internal <c>serve</c> command, started and left running when <c>jidota start</c> exits. Unlike the commands of
/// <see cref="ProcessRunner"/>, it is never waited for nor killed: it outlives the command that started it.
/// <list type="bullet">
/// <item>No console window on Windows (<see cref="ProcessStartInfo.CreateNoWindow"/>): the instance has a console of its own,
/// so closing the terminal, which ends the processes attached to its console, does not end it. The flag does nothing on
/// Linux.</item>
/// <item>Its standard input, output and error are pipes, never the terminal: a closed terminal leaves the instance nothing
/// to write to nor read from. The instance writes nothing on them but a start failure (<see cref="Errors"/>), read by
/// <c>jidota start</c> while it waits; once <c>jidota start</c> has exited, a write on a closed pipe is ignored by .NET.</item>
/// <item>On Linux, the instance leaves the session of the terminal itself, at the start of <c>serve</c>
/// (<c>Cli/Detach</c>, the one place that checks the OS for detaching, §2.2).</item>
/// </list>
/// </summary>
internal sealed class DetachedProcess : IDisposable
{
    private readonly Process _process;

    private DetachedProcess(Process process, Task<string> errors)
    {
        _process = process;
        Errors = errors;
    }

    public int Id => _process.Id;

    public bool HasExited => _process.HasExited;

    public int ExitCode => _process.ExitCode;

    /// <summary>What the process wrote on its standard error, complete once it has exited.</summary>
    public Task<string> Errors { get; }

    /// <param name="fileName">The executable: the running jidota, never a value from a ticket.</param>
    /// <param name="workingDirectory">Not the terminal's folder, which the instance would otherwise hold for as long as it runs.</param>
    public static DetachedProcess Start(string fileName, IReadOnlyList<string> arguments, string workingDirectory)
    {
        var info = new ProcessStartInfo(fileName)
        {
            // An argument list, never a shell (§9.2).
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            WorkingDirectory = workingDirectory,
        };
        foreach (var argument in arguments)
            info.ArgumentList.Add(argument);

        var process = Process.Start(info) ?? throw new InvalidOperationException($"{fileName} did not start.");
        // Nothing to read: the instance sees the end of its input at once.
        process.StandardInput.Close();
        // Read, so a write never blocks on a full pipe while jidota start waits; there is nothing in it to keep.
        _ = process.StandardOutput.ReadToEndAsync();
        return new DetachedProcess(process, process.StandardError.ReadToEndAsync());
    }

    /// <summary>Releases the handle only: the process keeps running.</summary>
    public void Dispose() => _process.Dispose();
}
