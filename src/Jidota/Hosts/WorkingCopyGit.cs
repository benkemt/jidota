namespace Jidota.Hosts;

/// <summary>
/// The git of <c>jidota pr collect | open</c> (ticket 39) and <c>jidota workitems</c> (ticket 40): commands in the owner's
/// working copy, where the branch-to-pr and workitems skills run, not in a clone of the jidota folder — Invariant 9 is about
/// the job loop. Each method is one command of
/// <c>branch_to_pr.py</c>, argv for argv; a command the script ran with <c>check=True</c> throws
/// <see cref="GitCommandException"/> with its message, <c>git &lt;first three arguments&gt; failed: &lt;stderr or stdout&gt;</c>.
/// </summary>
/// <remarks>
/// <see cref="PushBranchAsync"/> is the one push outside the job loop: the source branch named by the owner, to a branch of
/// the same name, never with force and never the destination (ARCHITECTURE.md §4 Privilege rules, Invariant 2).
/// </remarks>
internal sealed class WorkingCopyGit(IProcessRunner runner, CliRetry retry, string directory)
{
    private const string Git = "git";

    /// <summary>The folder the commands run in.</summary>
    public string Directory { get; } = directory;

    /// <summary><c>git rev-parse --show-toplevel</c> succeeds: the folder is in a git repository.</summary>
    public async Task<bool> IsRepositoryAsync(CancellationToken cancellationToken = default) =>
        (await RunAsync(["rev-parse", "--show-toplevel"], cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    /// <summary><c>git remote get-url origin</c>; empty when there is no origin.</summary>
    public async Task<string> OriginUrlAsync(CancellationToken cancellationToken = default) =>
        (await RunAsync(["remote", "get-url", "origin"], cancellationToken).ConfigureAwait(false)).Stdout.Trim();

    /// <summary><c>git fetch origin --quiet</c>, retried on a transient failure; <c>null</c> when it worked, git's message otherwise.</summary>
    public async Task<string?> FetchOriginAsync(CancellationToken cancellationToken = default)
    {
        var outcome = await retry.RunAsync(Request(["fetch", "origin", "--quiet"]), cancellationToken).ConfigureAwait(false);
        return outcome.Succeeded ? null : outcome.Result.Stderr.Trim();
    }

    /// <summary><c>git rev-parse --verify --quiet &lt;ref&gt;</c> succeeds.</summary>
    public async Task<bool> HasRefAsync(string reference, CancellationToken cancellationToken = default) =>
        (await RunAsync(["rev-parse", "--verify", "--quiet", reference], cancellationToken).ConfigureAwait(false)).ExitCode == 0;

    /// <summary><c>git rev-list --count &lt;range&gt;</c>.</summary>
    public async Task<int> CountAsync(string range, CancellationToken cancellationToken = default) =>
        int.Parse(await CheckedAsync(["rev-list", "--count", range], cancellationToken).ConfigureAwait(false), System.Globalization.CultureInfo.InvariantCulture);

    public Task<string> CurrentBranchAsync(CancellationToken cancellationToken = default) =>
        CheckedAsync(["branch", "--show-current"], cancellationToken);

    /// <summary><c>git status --porcelain --untracked-files=no</c>, trimmed.</summary>
    public Task<string> TrackedChangesAsync(CancellationToken cancellationToken = default) =>
        CheckedAsync(["status", "--porcelain", "--untracked-files=no"], cancellationToken);

    /// <summary><c>git log --reverse --format=%H%x1f%h%x1f%s &lt;range&gt;</c>, untrimmed.</summary>
    public Task<string> CommitsAsync(string range, CancellationToken cancellationToken = default) =>
        CheckedAsync(["log", "--reverse", "--format=%H%x1f%h%x1f%s", range], cancellationToken, trim: false);

    /// <summary><c>git log --format=%s &lt;ref&gt;</c>: every subject of the history of a ref, untrimmed.</summary>
    public Task<string> SubjectsAsync(string reference, CancellationToken cancellationToken = default) =>
        CheckedAsync(["log", "--format=%s", reference], cancellationToken, trim: false);

    /// <summary><c>git merge-tree --write-tree --name-only --no-messages &lt;base&gt; &lt;head&gt;</c>: exit 0 clean, 1 conflicts.</summary>
    public Task<ProcessResult> MergeTreeAsync(string baseRef, string head, CancellationToken cancellationToken = default) =>
        RunAsync(["merge-tree", "--write-tree", "--name-only", "--no-messages", baseRef, head], cancellationToken);

    /// <summary><c>git rev-parse &lt;ref&gt;^{tree}</c>.</summary>
    public Task<string> TreeAsync(string reference, CancellationToken cancellationToken = default) =>
        CheckedAsync(["rev-parse", $"{reference}^{{tree}}"], cancellationToken);

    /// <summary><c>git diff --name-status -M &lt;range&gt;</c>, untrimmed.</summary>
    public Task<string> NameStatusAsync(string range, CancellationToken cancellationToken = default) =>
        CheckedAsync(["diff", "--name-status", "-M", range], cancellationToken, trim: false);

    /// <summary><c>git diff --shortstat &lt;range&gt;</c>, trimmed.</summary>
    public Task<string> ShortStatAsync(string range, CancellationToken cancellationToken = default) =>
        CheckedAsync(["diff", "--shortstat", range], cancellationToken);

    /// <summary><c>git rev-parse --git-common-dir</c>: the git directory shared by every worktree of the repository.</summary>
    public Task<string> CommonDirectoryAsync(CancellationToken cancellationToken = default) =>
        CheckedAsync(["rev-parse", "--git-common-dir"], cancellationToken);

    /// <summary><c>git rev-parse --show-toplevel</c>, trimmed: the root of the working tree (<c>jidota workitems</c>, ticket 40).</summary>
    public Task<string> TopLevelAsync(CancellationToken cancellationToken = default) =>
        CheckedAsync(["rev-parse", "--show-toplevel"], cancellationToken);

    /// <summary><c>git ls-files</c>, untrimmed: the files git tracks, one per line (<c>jidota workitems</c>, ticket 40).</summary>
    public Task<string> TrackedFilesAsync(CancellationToken cancellationToken = default) =>
        CheckedAsync(["ls-files"], cancellationToken, trim: false);

    /// <summary>
    /// <c>git push -u origin &lt;branch&gt;:&lt;branch&gt;</c>, retried on a transient failure: the branch to the branch of the same
    /// name, never <c>--force</c>, so a push origin refuses stays refused. The name is checked first (§9.2): one starting with
    /// <c>-</c> would be read as an option.
    /// </summary>
    public Task<CliOutcome> PushBranchAsync(string branch, CancellationToken cancellationToken = default)
    {
        if (GitRefName.Validate(branch) is { } reason)
            throw new ArgumentException(reason, nameof(branch));
        return retry.RunAsync(Request(["push", "-u", "origin", $"{branch}:{branch}"]), cancellationToken);
    }

    private ProcessRequest Request(string[] arguments) => new(Git, arguments) { WorkingDirectory = Directory };

    private Task<ProcessResult> RunAsync(string[] arguments, CancellationToken cancellationToken) =>
        runner.RunAsync(Request(arguments), cancellationToken);

    // The script's run(check=True): the output, or its message with the first three arguments.
    private async Task<string> CheckedAsync(string[] arguments, CancellationToken cancellationToken, bool trim = true)
    {
        var result = await RunAsync(arguments, cancellationToken).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            var detail = result.Stderr.Trim() is { Length: > 0 } stderr ? stderr : result.Stdout.Trim();
            throw new GitCommandException($"git {string.Join(' ', arguments.Take(3))} failed: {detail}");
        }
        // subprocess text mode reads "\r\n" as "\n".
        var output = result.Stdout.Replace("\r\n", "\n");
        return trim ? output.Trim() : output;
    }
}
