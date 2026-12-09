using System.Diagnostics;

namespace Jidota.Tests.Jobs;

/// <summary>A bare git origin for the tests that create jobs with real git (tickets 26, 27).</summary>
internal static class TestOrigin
{
    /// <summary>
    /// A bare origin at <c>&lt;root&gt;/remote/github.com/owner/&lt;name&gt;.git</c>, a code_repo the git host accepts, with one
    /// commit on main. Returns its path with forward slashes, as a ticket's <c>code_repo</c>. <paramref name="under"/> and
    /// <paramref name="extension"/> give another remote form, such as <c>dev.azure.com/org/proj/_git/&lt;name&gt;</c> (ticket 44).
    /// </summary>
    public static string Create(string root, string name, string under = "github.com/owner", string extension = ".git")
    {
        var origin = Path.Combine([root, "remote", .. under.Split('/'), name + extension]);
        var seed = Path.Combine(root, "seed-" + name);
        Git(root, "init", "--bare", "--initial-branch=main", origin);
        Git(root, "init", "--initial-branch=main", seed);
        File.WriteAllText(Path.Combine(seed, "README.md"), "first\n");
        Git(seed, "add", "README.md");
        Git(seed, "-c", "user.email=test@example.com", "-c", "user.name=Test", "commit", "-q", "-m", "first");
        Git(seed, "push", "-q", origin.Replace('\\', '/'), "main");
        return origin.Replace('\\', '/');
    }

    private static void Git(string folder, params string[] arguments)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = folder, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        using var process = Process.Start(start)!;
        process.StandardOutput.ReadToEnd();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        Assert.True(process.ExitCode == 0, $"git {string.Join(' ', arguments)}: {stderr}");
    }
}
