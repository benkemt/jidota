using System.Runtime.InteropServices;

namespace Jidota.Cli;

/// <summary>
/// The instance leaves the terminal it was started from (ARCHITECTURE.md §9.1 runs in the background, §11 To verify: Linux
/// detach; ticket 32). The one place that checks the OS for detaching (§2.2):
/// <list type="bullet">
/// <item>Linux (and any OS but Windows): <c>serve</c> calls <c>setsid()</c> first thing, as the <c>setsid</c> command does: a
/// session of its own, with no controlling terminal, so the hang-up sent when the terminal closes never reaches it, nor a
/// Ctrl+C typed there. It succeeds when <c>serve</c> was started by <c>jidota start</c>, which is never a process group
/// leader; a <c>serve</c> typed in a shell, which leads its own group, stays where it is.</item>
/// <item>Windows: nothing to do here; <c>jidota start</c> starts the instance with no console window
/// (<see cref="Hosts.DetachedProcess"/>), on a console of its own.</item>
/// </list>
/// </summary>
internal static class Detach
{
    /// <summary>A new session on Linux; <c>null</c> when done or not needed, otherwise why it was not done.</summary>
    public static string? FromTerminal()
    {
        if (OperatingSystem.IsWindows())
            return null;
        return SetSid() >= 0 ? null : $"setsid failed (errno {Marshal.GetLastPInvokeError()}): the instance stays in the session of its terminal";
    }

    // DllImport rather than LibraryImport: no argument to marshal, and no unsafe code to allow in the project for it.
#pragma warning disable SYSLIB1054
    [DllImport("libc", EntryPoint = "setsid", SetLastError = true)]
    private static extern int SetSid();
#pragma warning restore SYSLIB1054
}
