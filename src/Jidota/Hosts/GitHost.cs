using Jidota.Jobs;

namespace Jidota.Hosts;

/// <summary>
/// Where the git host may work: the clones folder of <c>config.json</c> and
/// <c>&lt;data&gt;/jidota/worktrees/</c> (ARCHITECTURE.md §5 Clone, Worktree; Invariant 9).
/// </summary>
internal sealed record GitFolders(string ClonesFolder, string WorktreesFolder)
{
    public static GitFolders From(JidotaPaths paths, JidotaConfig config) =>
        new(config.ClonesFolder ?? paths.DefaultClonesFolder, paths.WorktreesFolder);
}

/// <summary>The commit an agent run starts from (ARCHITECTURE.md §5, <c>agent_runs</c>).</summary>
/// <param name="Clean"><c>git status --porcelain</c> printed nothing.</param>
internal sealed record StartingCommit(string Head, bool Clean);

/// <summary>One commit of the job branch: <c>%H</c> and <c>%s</c>.</summary>
internal sealed record JobCommit(string Sha, string Subject);

/// <summary>What a job changed against its start branch (ARCHITECTURE.md §5, Job result).</summary>
internal sealed record JobChanges(string Diff, string DiffStat, IReadOnlyList<JobCommit> Commits);

/// <summary>
/// The outcome of a worktree removal: <paramref name="Reason"/> is git's message when the worktree
/// was kept (uncommitted changes, Invariant 10).
/// </summary>
internal sealed record WorktreeRemoval(bool Removed, string? Reason);

/// <summary>A git read that failed where it should not (a worktree that is not one); the message is git's.</summary>
internal sealed class GitCommandException(string message) : Exception(message);

/// <summary>
/// Every git operation of jidota, deterministic and with arguments only (ARCHITECTURE.md §4
/// <c>Hosts/Git</c>, ticket 08). The clone and worktree paths are never passed in: they are built
/// from the <c>code_repo</c> and the job id, under <see cref="GitFolders"/> (Invariant 9).
/// </summary>
/// <remarks>
/// The only component that pushes (§4 Privilege rules), and it pushes <c>factory/&lt;job-id&gt;</c>
/// only, never with force (Invariant 2): <see cref="PushAsync"/> takes a job id, not a branch name.
/// </remarks>
internal interface IGitHost
{
    /// <summary><c>&lt;clones&gt;/&lt;host&gt;/&lt;repo&gt;</c> of a <c>code_repo</c>.</summary>
    string ClonePath(string codeRepo);

    /// <summary><c>&lt;data&gt;/jidota/worktrees/&lt;job-id&gt;</c>.</summary>
    string WorktreePath(string jobId);

    /// <summary>Clones on the first job of a repository (the clone is kept), otherwise fetches (§5 Clone).</summary>
    Task<CliOutcome> CloneOrFetchAsync(string codeRepo, CancellationToken cancellationToken = default);

    /// <summary><c>git clone -- &lt;code_repo&gt; &lt;clones&gt;/&lt;host&gt;/&lt;repo&gt;</c>, retried on transient failures.</summary>
    Task<CliOutcome> CloneAsync(string codeRepo, CancellationToken cancellationToken = default);

    /// <summary><c>git -C &lt;clone&gt; fetch origin</c>, retried on transient failures.</summary>
    Task<CliOutcome> FetchAsync(string codeRepo, CancellationToken cancellationToken = default);

    /// <summary>Whether <c>origin/&lt;start_branch&gt;</c> exists in the clone, as of the last fetch.</summary>
    Task<bool> StartBranchExistsAsync(string codeRepo, string startBranch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Creates the worktree on a new branch <c>factory/&lt;job-id&gt;</c> at <c>origin/&lt;start_branch&gt;</c>,
    /// without checkout: safe under the scheduler lock (§7.4). <see cref="FillWorktreeAsync"/> fills it.
    /// </summary>
    Task<CliOutcome> AddWorktreeAsync(string codeRepo, string startBranch, string jobId, CancellationToken cancellationToken = default);

    /// <summary><c>git -C &lt;worktree&gt; reset --hard -q</c>: writes the files, outside the lock.</summary>
    Task<CliOutcome> FillWorktreeAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>HEAD of the worktree and whether it is clean, before an agent run.</summary>
    Task<StartingCommit> StartingCommitAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>Diff, diff stat and commits of <c>factory/&lt;job-id&gt;</c> against <c>origin/&lt;start_branch&gt;</c>.</summary>
    Task<JobChanges> ChangesAsync(string startBranch, string jobId, CancellationToken cancellationToken = default);

    /// <summary><c>git -C &lt;worktree&gt; push -u origin factory/&lt;job-id&gt;</c>, retried on transient failures.</summary>
    Task<CliOutcome> PushAsync(string jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>git worktree remove</c> without <c>--force</c>, then <c>git worktree prune</c>: a worktree
    /// with uncommitted changes is kept and the reason returned (Invariant 10).
    /// </summary>
    Task<WorktreeRemoval> RemoveWorktreeAsync(string codeRepo, string jobId, CancellationToken cancellationToken = default);

    /// <summary>The lines of <c>git status --porcelain --untracked-files=no</c>; empty when there are none.</summary>
    Task<IReadOnlyList<string>> UncommittedChangesAsync(string jobId, CancellationToken cancellationToken = default);
}

internal sealed class GitHost(IProcessRunner runner, CliRetry retry, GitFolders folders) : IGitHost
{
    private const string Git = "git";
    private const string Origin = "origin";

    public string ClonePath(string codeRepo)
    {
        // code_repo is an untrusted ticket value (§9.2): only a GitHub or Azure DevOps remote is cloned,
        // and its key, checked by RemoteRepository, names the folder.
        var repository = RemoteRepository.Parse(codeRepo)
            ?? throw new ArgumentException($"code_repo '{codeRepo}': {RemoteRepository.UnknownHost}", nameof(codeRepo));
        return Inside(folders.ClonesFolder, Path.Combine([folders.ClonesFolder, .. repository.Key.Split('/')]));
    }

    public string WorktreePath(string jobId)
    {
        // The job id becomes a folder and the pushed branch: only an id JobNaming builds is accepted.
        if (!JobNaming.IsJobId(jobId))
            throw new ArgumentException($"'{jobId}' is not a job id.", nameof(jobId));
        return Inside(folders.WorktreesFolder, Path.Combine(folders.WorktreesFolder, jobId));
    }

    public async Task<CliOutcome> CloneOrFetchAsync(string codeRepo, CancellationToken cancellationToken = default) =>
        Directory.Exists(ClonePath(codeRepo))
            ? await FetchAsync(codeRepo, cancellationToken).ConfigureAwait(false)
            : await CloneAsync(codeRepo, cancellationToken).ConfigureAwait(false);

    public Task<CliOutcome> CloneAsync(string codeRepo, CancellationToken cancellationToken = default)
    {
        var clone = ClonePath(codeRepo);
        // git clone creates the folders below; the command still runs from inside the jidota folder.
        Directory.CreateDirectory(folders.ClonesFolder);
        // "--": a code_repo starting with "-" is a repository, never an option (§9.2, option injection).
        return retry.RunAsync(Request(folders.ClonesFolder, ["clone", "--", codeRepo.Trim(), clone]), cancellationToken);
    }

    public Task<CliOutcome> FetchAsync(string codeRepo, CancellationToken cancellationToken = default) =>
        retry.RunAsync(InClone(codeRepo, ["fetch", Origin]), cancellationToken);

    public async Task<bool> StartBranchExistsAsync(string codeRepo, string startBranch, CancellationToken cancellationToken = default)
    {
        var result = await runner.RunAsync(
            InClone(codeRepo, ["rev-parse", "--verify", "--quiet", $"refs/remotes/{Origin}/{Checked(startBranch)}"]),
            cancellationToken).ConfigureAwait(false);
        // --verify --quiet: exit 1 and no message when the ref is missing; anything else is an error.
        return result switch
        {
            { Succeeded: true } => true,
            { ExitCode: 1, TimedOut: false } => false,
            _ => throw new GitCommandException(CliErrors.Message(result)),
        };
    }

    public Task<CliOutcome> AddWorktreeAsync(string codeRepo, string startBranch, string jobId, CancellationToken cancellationToken = default) =>
        // --no-checkout: on a large repository a checkout under the scheduler lock would hold every
        // other decision (§7.4, trap of §11). Always from origin/<start_branch>, never a local branch.
        RunLocalAsync(InClone(codeRepo,
            ["worktree", "add", "--no-checkout", "-b", JobNaming.Branch(jobId), WorktreePath(jobId), $"{Origin}/{Checked(startBranch)}"]),
            cancellationToken);

    public Task<CliOutcome> FillWorktreeAsync(string jobId, CancellationToken cancellationToken = default) =>
        RunLocalAsync(InWorktree(jobId, ["reset", "--hard", "-q"]), cancellationToken);

    public async Task<StartingCommit> StartingCommitAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var head = await ReadAsync(InWorktree(jobId, ["rev-parse", "HEAD"]), cancellationToken).ConfigureAwait(false);
        var status = await ReadAsync(InWorktree(jobId, ["status", "--porcelain"]), cancellationToken).ConfigureAwait(false);
        return new StartingCommit(head.Trim(), status.Trim().Length == 0);
    }

    public async Task<JobChanges> ChangesAsync(string startBranch, string jobId, CancellationToken cancellationToken = default)
    {
        var start = $"{Origin}/{Checked(startBranch)}";
        var branch = JobNaming.Branch(jobId);
        // Three dots: what the branch changed since it left the start branch, whatever moved there since.
        var diff = await ReadAsync(InWorktree(jobId, ["diff", $"{start}...{branch}"]), cancellationToken).ConfigureAwait(false);
        var stat = await ReadAsync(InWorktree(jobId, ["diff", "--stat", $"{start}...{branch}"]), cancellationToken).ConfigureAwait(false);
        var log = await ReadAsync(InWorktree(jobId, ["log", "--format=%H%x09%s", $"{start}..{branch}"]), cancellationToken).ConfigureAwait(false);

        var commits = log.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => line.TrimEnd('\r').Split('\t', 2))
            .Select(parts => new JobCommit(parts[0], parts.Length > 1 ? parts[1] : ""))
            .ToList();
        return new JobChanges(diff, stat, commits);
    }

    public Task<CliOutcome> PushAsync(string jobId, CancellationToken cancellationToken = default) =>
        // Invariant 2: the branch is built here from the job id, so no other branch can be pushed;
        // no --force, so a rejected push stays rejected (the job goes to needs-human, §11).
        retry.RunAsync(InWorktree(jobId, ["push", "-u", Origin, JobNaming.Branch(jobId)]), cancellationToken);

    public async Task<WorktreeRemoval> RemoveWorktreeAsync(string codeRepo, string jobId, CancellationToken cancellationToken = default)
    {
        var worktree = WorktreePath(jobId);
        var removed = true;
        string? reason = null;
        // A folder already gone only leaves git's record of it, which prune clears (as factory.py does).
        if (Directory.Exists(worktree))
        {
            // Never --force: git refuses a worktree with changes, and it is kept (Invariant 10).
            var result = await runner.RunAsync(InClone(codeRepo, ["worktree", "remove", worktree]), cancellationToken).ConfigureAwait(false);
            removed = result.Succeeded;
            reason = removed ? null : CliErrors.Message(result);
        }

        await runner.RunAsync(InClone(codeRepo, ["worktree", "prune"]), cancellationToken).ConfigureAwait(false);
        return new WorktreeRemoval(removed, reason);
    }

    public async Task<IReadOnlyList<string>> UncommittedChangesAsync(string jobId, CancellationToken cancellationToken = default)
    {
        var status = await ReadAsync(InWorktree(jobId, ["status", "--porcelain", "--untracked-files=no"]), cancellationToken).ConfigureAwait(false);
        return status.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToList();
    }

    // git -C <clone> …, run from the clone: every command stays in the jidota folder (Invariant 9).
    private ProcessRequest InClone(string codeRepo, string[] arguments) => Request(ClonePath(codeRepo), ["-C", ClonePath(codeRepo), .. arguments]);

    private ProcessRequest InWorktree(string jobId, string[] arguments) => Request(WorktreePath(jobId), ["-C", WorktreePath(jobId), .. arguments]);

    private static ProcessRequest Request(string workingDirectory, string[] arguments) =>
        new(Git, arguments) { WorkingDirectory = workingDirectory };

    // A local command: no network, so no retry; a failure is typed and carries git's message.
    private async Task<CliOutcome> RunLocalAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return CliErrors.Classify(result) is { } kind
            ? new CliOutcome(result, new CliFailure(kind, CliErrors.Message(result)))
            : new CliOutcome(result, null);
    }

    private async Task<string> ReadAsync(ProcessRequest request, CancellationToken cancellationToken)
    {
        var result = await runner.RunAsync(request, cancellationToken).ConfigureAwait(false);
        return result.Succeeded ? result.Stdout : throw new GitCommandException(CliErrors.Message(result));
    }

    // Branch values are validated before use (§9.2, ticket 06); they are passed prefixed
    // (origin/…, refs/remotes/origin/…), so they can never be read as an option.
    private static string Checked(string startBranch) =>
        GitRefName.Validate(startBranch) is { } reason ? throw new ArgumentException(reason, nameof(startBranch)) : startBranch;

    // Invariant 9: a path built here is under its root, whatever the value it was built from.
    private static string Inside(string root, string path)
    {
        var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(path);
        if (!fullPath.StartsWith(fullRoot, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException($"'{fullPath}' is outside '{fullRoot}': jidota runs git only in its own folder.");
        return fullPath;
    }
}
