using System.Net;
using System.Text.RegularExpressions;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Tests.Data;
using Jidota.Tests.Web;
using Jidota.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Jidota.Tests.Cli;

// Ticket 32, §11 To verify: on Linux, the instance started by `jidota start` is detached from the terminal (a session of its
// own, as setsid gives) and survives the terminal being closed. The real executable, against PostgreSQL (Testcontainers),
// with its data folder in XDG_DATA_HOME; gh, az and claude may be missing: the poll is then skipped, the instance runs.
[Trait("Category", "Integration")]
public sealed partial class StartDetachedTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-start-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [SkippableFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")] // Skip.IfNot below is the guard
    public async Task On_Linux_jidota_start_from_a_shell_that_hangs_up_and_exits_leaves_an_instance_that_answers()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "the detach of §11 is checked on Linux");

        // <data> is XDG_DATA_HOME on Linux (§2.2 Paths): the instance started by the shell uses this folder.
        var data = Path.Combine(_root, "data");
        var paths = new JidotaPaths(data);
        var connection = new NpgsqlConnectionStringBuilder(await postgres.NewDatabaseAsync());
        var port = Cli.FreePort();
        (LocalApiTests.Config with
        {
            ApiPort = port,
            Postgres = new PostgresConnection { Host = connection.Host!, Port = connection.Port, Database = connection.Database!, User = connection.Username! },
        }).Save(paths);
        new LocalSecrets(paths).WritePostgresPassword(connection.Password!);
        await new JidotaDatabase(connection.ConnectionString, SecretSet.Empty).MigrateAsync();

        // A gh that is not signed in, first on PATH: the recovery and the poll read the Project and fail as with no session,
        // whether or not the machine has gh (`jidota init` requires it; the recovery does not start without one).
        var bin = Directory.CreateDirectory(Path.Combine(_root, "bin")).FullName;
        var gh = Path.Combine(bin, "gh");
        File.WriteAllText(gh, "#!/bin/sh\necho 'gh: not signed in (test stand-in)' >&2\nexit 4\n");
        File.SetUnixFileMode(gh, (UnixFileMode)0b111_101_101); // 0755

        // A shell leading a session of its own, as the one of a terminal: it runs `jidota start`, then sends the hang-up of a
        // closed terminal to its whole process group, and is gone. An instance left in that group would end with it.
        var jidota = Path.Combine(AppContext.BaseDirectory, "jidota");
        const string Script = "\"$0\" start > \"$1/start.out\" 2>&1; echo $? > \"$1/start.code\"; kill -HUP 0";
        var shell = await new ProcessRunner(NullLogger<ProcessRunner>.Instance).RunAsync(
            new ProcessRequest("setsid", ["-w", "sh", "-c", Script, jidota, _root])
            {
                Environment = new Dictionary<string, string?>
                {
                    ["XDG_DATA_HOME"] = data,
                    ["PATH"] = bin + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH"),
                },
                Timeout = TimeSpan.FromMinutes(2),
            });

        var started = File.ReadAllText(Path.Combine(_root, "start.out"));
        Assert.True(File.ReadAllText(Path.Combine(_root, "start.code")).Trim() == "0", $"jidota start: {started}");
        Assert.NotEqual(0, shell.ExitCode); // the shell ended on its hang-up
        var pid = int.Parse(ProcessId().Match(started).Groups[1].Value);
        try
        {
            // The instance still answers, with the token its start wrote.
            using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };
            using var request = new HttpRequestMessage(HttpMethod.Get, "api/status");
            request.Headers.Add(LocalApi.TokenHeader, new LocalSecrets(paths).ReadApiToken());
            using (var status = await http.SendAsync(request))
                Assert.Equal(HttpStatusCode.OK, status.StatusCode);

            // A session of its own: field 6 of /proc/<pid>/stat is the session id, the pid itself for a session leader.
            var stat = File.ReadAllText($"/proc/{pid}/stat");
            Assert.Equal(pid.ToString(), stat[(stat.LastIndexOf(')') + 2)..].Split(' ')[3]);

            Assert.Contains("jidota: running", Cli.Run(paths, "status").Output);
            Assert.Equal(0, Cli.Run(paths, "stop").Exit);
            for (var i = 0; i < 150 && !HasExited(pid); i++)
                await Task.Delay(200);
            Assert.True(HasExited(pid), "the instance exits after jidota stop");
            Assert.Contains("jidota: not running", Cli.Run(paths, "status").Output);
        }
        finally
        {
            if (!HasExited(pid))
                System.Diagnostics.Process.GetProcessById(pid).Kill(entireProcessTree: true);
        }
    }

    private static bool HasExited(int pid)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(pid);
            return process.HasExited;
        }
        catch (ArgumentException)
        {
            return true;
        }
    }

    [GeneratedRegex(@"\(process (\d+)\)")]
    private static partial Regex ProcessId();
}
