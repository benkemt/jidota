using System.CommandLine;
using Jidota.Data;
using Jidota.Hosts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Cli;

/// <summary>One worktree <c>jidota clean</c> acted on: removed, or kept with git's reason.</summary>
internal sealed record CleanedWorktree(string JobId, JobStage Stage, string Path, bool Removed, string? Reason);

/// <summary>
/// The worktrees of done and cancelled jobs (ARCHITECTURE.md §5 Worktree, §6 <c>jidota clean</c>; ticket 32): removed, never
/// one with uncommitted changes (Invariant 10), which is kept and reported with the reason. Removal goes through
/// <see cref="IGitHost.RemoveWorktreeAsync"/>: <c>git worktree remove</c> without <c>--force</c>, which refuses a worktree
/// with changes and says why. The branch, the job folder and the job are kept; no job is written.
/// </summary>
internal sealed class WorktreeCleaner(JidotaDatabase database, IGitHost git, ILogger<WorktreeCleaner> logger)
{
    public async Task<IReadOnlyList<CleanedWorktree>> CleanAsync(CancellationToken cancellationToken = default)
    {
        List<Job> jobs;
        await using (var db = database.CreateContext())
        {
            jobs = await db.Jobs.AsNoTracking()
                // Done and cancelled: the jobs that are over, whose worktree no step uses again (§4).
                .Where(j => j.Stage == JobStage.Done || j.Stage == JobStage.Cancelled)
                .OrderBy(j => j.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var cleaned = new List<CleanedWorktree>();
        foreach (var job in jobs)
        {
            // The path built by the git host from the job id, under the worktrees folder (Invariant 9); a worktree already
            // gone (removed by cancel or an earlier clean) has nothing to clean.
            var worktree = git.WorktreePath(job.Id);
            if (!Directory.Exists(worktree))
                continue;

            var removal = await git.RemoveWorktreeAsync(job.CodeRepository, job.Id, cancellationToken).ConfigureAwait(false);
            cleaned.Add(new CleanedWorktree(job.Id, job.Stage, worktree, removal.Removed, removal.Reason));
            using (logger.BeginJobScope(job.Id))
            {
                if (removal.Removed)
                    logger.LogInformation("Worktree {worktree} removed by clean", worktree);
                else
                    logger.LogWarning("Worktree {worktree} kept by clean: {reason}", worktree, removal.Reason);
            }
        }
        return cleaned;
    }
}

/// <summary>
/// <c>jidota clean</c> (§6: needs no running instance): runs in-process, with its own few services, as <c>jidota init</c>
/// does. Every worktree removed or kept is reported; a worktree kept is not an error, the command exits 0.
/// </summary>
internal static class CleanCommand
{
    public const string Description =
        "Remove the worktrees of done and cancelled jobs. A worktree with uncommitted changes is never removed: it is kept, " +
        "and reported with the reason.";

    public static Command Create(Func<JidotaPaths> paths) =>
        InstanceCommands.Define(new Command("clean", Description), paths, (_, io, ct) => RunAsync(io, ct));

    private static async Task<int> RunAsync(CommandIo io, CancellationToken cancellationToken)
    {
        var config = JidotaConfig.Load(io.Paths);
        using var loggers = JidotaLogging.CreateLoggerFactory(new LoggingOptions { Folder = io.Paths.LogsFolder });
        var runner = new ProcessRunner(loggers.CreateLogger<ProcessRunner>());
        var git = new GitHost(runner, new CliRetry(runner, loggers.CreateLogger<CliRetry>(), new CliRetryOptions()), GitFolders.From(io.Paths, config));
        // clean reads jobs and writes no row: there is nothing for a masker to mask.
        var database = JidotaDatabase.From(config, new LocalSecrets(io.Paths), Recording.SecretSet.Empty);

        IReadOnlyList<CleanedWorktree> cleaned;
        try
        {
            cleaned = await new WorktreeCleaner(database, git, loggers.CreateLogger<WorktreeCleaner>()).CleanAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Npgsql.NpgsqlException e)
        {
            await io.Error.WriteLineAsync($"cannot read the jobs from PostgreSQL: {e.Message}").ConfigureAwait(false);
            return ExitCodes.Error;
        }

        if (cleaned.Count == 0)
        {
            await io.Output.WriteLineAsync("no worktree of a done or cancelled job to remove").ConfigureAwait(false);
            return ExitCodes.Ok;
        }
        foreach (var worktree in cleaned)
            await io.Output.WriteLineAsync(worktree.Removed
                ? $"removed {worktree.Path} (job {worktree.JobId}, {Stage(worktree.Stage)})"
                : $"kept {worktree.Path} (job {worktree.JobId}, {Stage(worktree.Stage)}): {worktree.Reason}").ConfigureAwait(false);
        await io.Output.WriteLineAsync($"{cleaned.Count(w => w.Removed)} worktree(s) removed, {cleaned.Count(w => !w.Removed)} kept").ConfigureAwait(false);
        return ExitCodes.Ok;
    }

    private static string Stage(JobStage stage) => System.Text.Json.JsonNamingPolicy.KebabCaseLower.ConvertName(stage.ToString());
}
