using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Tests.Data;
using Jidota.Tests.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;

namespace Jidota.Tests.Cli;

// Ticket 32: `jidota clean` against PostgreSQL (Testcontainers) and real git, with a bare repository as origin named
// <tmp>/remote/github.com/owner/repo.git (a code_repo the git host accepts, ticket 06), as in GitHostTests.
[Trait("Category", "Integration")]
public sealed class CleanCommandTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>, IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("jidota-clean-").FullName;

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            File.SetAttributes(file, FileAttributes.Normal); // git writes its objects read-only
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public async Task Clean_removes_the_clean_worktrees_of_done_and_cancelled_jobs_and_keeps_a_dirty_one_with_its_reason()
    {
        // The data folder of `jidota init`: config.json and secrets.json for the test database.
        var paths = new JidotaPaths(Path.Combine(_root, "data"));
        var connection = new NpgsqlConnectionStringBuilder(await postgres.NewDatabaseAsync());
        (LocalApiTests.Config with
        {
            Postgres = new PostgresConnection { Host = connection.Host!, Port = connection.Port, Database = connection.Database!, User = connection.Username! },
        }).Save(paths);
        new LocalSecrets(paths).WritePostgresPassword(connection.Password!);
        var database = new JidotaDatabase(connection.ConnectionString, SecretSet.Empty);
        await database.MigrateAsync();

        var origin = Path.Combine(_root, "remote", "github.com", "owner", "repo.git");
        var codeRepo = origin.Replace('\\', '/');
        var seed = Path.Combine(_root, "seed");
        Git(_root, "init", "--bare", "--initial-branch=main", origin);
        Git(_root, "init", "--initial-branch=main", seed);
        File.WriteAllText(Path.Combine(seed, "README.md"), "seed\n");
        Git(seed, "add", "README.md");
        Git(seed, "-c", "user.name=jidota tests", "-c", "user.email=tests@jidota.invalid", "-c", "commit.gpgsign=false", "commit", "-q", "-m", "first");
        Git(seed, "push", codeRepo, "main");

        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var git = new GitHost(runner, new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions()), GitFolders.From(paths, JidotaConfig.Load(paths)));
        Assert.True((await git.CloneOrFetchAsync(codeRepo)).Succeeded);

        var jobs = new (string Id, JobStage Stage)[]
        {
            ("001-t1-done-clean", JobStage.Done),
            ("002-t2-done-dirty", JobStage.Done),
            ("003-t3-cancelled-untracked", JobStage.Cancelled),
            ("004-t4-cancelled-clean", JobStage.Cancelled),
            ("005-t5-still-open", JobStage.NeedsHuman),
        };
        await using (var db = database.CreateContext())
        {
            foreach (var (id, stage) in jobs)
            {
                Assert.True((await git.AddWorktreeAsync(codeRepo, "main", id)).Succeeded);
                Assert.True((await git.FillWorktreeAsync(id)).Succeeded);
                var job = LocalApiTests.NewJob(id, stage, DateTimeOffset.UtcNow);
                job.CodeRepository = codeRepo;
                job.Worktree = git.WorktreePath(id);
                db.Jobs.Add(job);
            }
            await db.SaveChangesAsync();
        }
        // Uncommitted changes: a modified tracked file, and a new file never added.
        File.WriteAllText(Path.Combine(git.WorktreePath("002-t2-done-dirty"), "README.md"), "changed, not committed\n");
        File.WriteAllText(Path.Combine(git.WorktreePath("003-t3-cancelled-untracked"), "notes.txt"), "not added\n");

        var run = Cli.Run(paths, "clean");

        Assert.Equal(0, run.Exit);
        Assert.Equal("", run.Error);
        Assert.False(Directory.Exists(git.WorktreePath("001-t1-done-clean")));
        Assert.False(Directory.Exists(git.WorktreePath("004-t4-cancelled-clean")));
        // Invariant 10: never a worktree with uncommitted changes, and the change is still there.
        Assert.Equal("changed, not committed\n", File.ReadAllText(Path.Combine(git.WorktreePath("002-t2-done-dirty"), "README.md")));
        Assert.True(File.Exists(Path.Combine(git.WorktreePath("003-t3-cancelled-untracked"), "notes.txt")));
        // An open job is not clean's.
        Assert.True(Directory.Exists(git.WorktreePath("005-t5-still-open")));

        var lines = run.Output.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(5, lines.Length);
        Assert.Equal($"removed {git.WorktreePath("001-t1-done-clean")} (job 001-t1-done-clean, done)", lines[0]);
        Assert.StartsWith($"kept {git.WorktreePath("002-t2-done-dirty")} (job 002-t2-done-dirty, done): ", lines[1]);
        Assert.Contains("modified or untracked files", lines[1]); // git's reason
        Assert.StartsWith($"kept {git.WorktreePath("003-t3-cancelled-untracked")} (job 003-t3-cancelled-untracked, cancelled): ", lines[2]);
        Assert.Equal($"removed {git.WorktreePath("004-t4-cancelled-clean")} (job 004-t4-cancelled-clean, cancelled)", lines[3]);
        Assert.Equal("2 worktree(s) removed, 2 kept", lines[4]);

        // The branches are kept; a second clean finds only the two dirty worktrees again.
        Assert.Contains("factory/001-t1-done-clean", Git(git.ClonePath(codeRepo), "branch", "--list", "factory/*"));
        var again = Cli.Run(paths, "clean");
        Assert.Equal(0, again.Exit);
        Assert.EndsWith("0 worktree(s) removed, 2 kept" + Environment.NewLine, again.Output);
    }

    private static string Git(string folder, params string[] arguments)
    {
        var result = new ProcessRunner(NullLogger<ProcessRunner>.Instance)
            .RunAsync(new ProcessRequest("git", ["-C", folder, .. arguments]))
            .GetAwaiter().GetResult();
        Assert.True(result.Succeeded, $"git {string.Join(' ', arguments)}: {result.Stderr}");
        return result.Stdout;
    }
}
