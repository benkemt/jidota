using System.Text;
using System.Text.Json;

namespace Jidota.Hosts;

/// <summary>
/// Every <c>az</c> call for pull requests on Azure DevOps Repos (ARCHITECTURE.md §4
/// <c>Hosts/AzureDevOps</c>, ticket 10): the operations of the GitHub host, plus the link of the
/// <c>(scope)</c> work items. The repository is a <see cref="RemoteRepository"/> of ticket 06: its
/// organisation, project and name, URL-decoded. Each method throws <see cref="CliFailureException"/>
/// with the typed failure of ticket 07 after the retries.
/// </summary>
/// <remarks>
/// A pull request is opened as a draft, and no method publishes, approves or completes one
/// (Invariant 2). Nothing is read from or written to a work item but the pull request link (§1 non-goal).
/// </remarks>
internal interface IAzureDevOpsHost
{
    /// <summary><c>https://dev.azure.com/&lt;org&gt;/&lt;project&gt;/_git/&lt;repo&gt;/pullrequest/&lt;n&gt;</c>, each part URL-encoded.</summary>
    string PullRequestUrl(RemoteRepository repository, int number);

    /// <summary>The active pull request whose source is <paramref name="branch"/>, or <c>null</c>.</summary>
    Task<PullRequestRef?> FindOpenPullRequestAsync(RemoteRepository repository, string branch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Opens a draft pull request of <paramref name="branch"/> into <paramref name="startBranch"/>; the
    /// description is cut to fit Azure DevOps, pointing to <paramref name="jobFolder"/> (<see cref="AzureDevOpsHost.Description"/>).
    /// </summary>
    Task<PullRequestRef> CreateDraftPullRequestAsync(RemoteRepository repository, string startBranch, string branch, string subject,
        string body, string jobFolder, CancellationToken cancellationToken = default);

    /// <summary>Sets the title and the description (cut as at creation) of a pull request.</summary>
    Task UpdatePullRequestAsync(RemoteRepository repository, int number, string subject, string body, string jobFolder,
        CancellationToken cancellationToken = default);

    /// <summary><c>active</c> → open, <c>completed</c> → merged, any other status → closed.</summary>
    Task<PullRequestStatus> PullRequestStatusAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default);

    /// <summary>Abandons a pull request (cancel of a job, §4).</summary>
    Task ClosePullRequestAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default);

    /// <summary>Links work items to a pull request; nothing else of the work items is touched.</summary>
    Task LinkWorkItemsAsync(RemoteRepository repository, int number, IReadOnlyList<int> workItemIds, CancellationToken cancellationToken = default);
}

internal sealed class AzureDevOpsHost(CliRetry retry, Recording.ISecretMasker masker) : IAzureDevOpsHost
{
    private const string Az = "az";

    /// <summary>The longest description Azure DevOps takes (<c>ADO_DESCRIPTION_MAX</c> of <c>factory.py</c>, §8.3).</summary>
    public const int DescriptionMax = 4000;

    /// <summary>Where a description too long is cut, leaving room for the pointer (<c>factory.py</c>: 4000 − 80).</summary>
    public const int DescriptionCut = 3920;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// <paramref name="body"/> when it fits in <see cref="DescriptionMax"/> characters; otherwise its first
    /// <see cref="DescriptionCut"/> characters and <c>… truncated: see &lt;job folder&gt;</c>. A job folder
    /// path long enough to pass the limit cuts the body earlier: the description never exceeds it.
    /// </summary>
    public static string Description(string body, string jobFolder)
    {
        if (body.Length <= DescriptionMax)
            return body;
        var pointer = $"\n\n… truncated: see {jobFolder}";
        var cut = Math.Max(0, Math.Min(DescriptionCut, DescriptionMax - pointer.Length));
        // Never split a surrogate pair: half a character is not text Azure DevOps can store.
        if (cut > 0 && char.IsHighSurrogate(body[cut - 1]))
            cut--;
        var description = body[..cut] + pointer;
        return description.Length <= DescriptionMax ? description : description[..DescriptionMax];
    }

    public string PullRequestUrl(RemoteRepository repository, int number)
    {
        var ado = Checked(repository);
        return $"https://dev.azure.com/{Uri.EscapeDataString(ado.Owner)}/{Uri.EscapeDataString(ado.Project!)}"
               + $"/_git/{Uri.EscapeDataString(ado.Name)}/pullrequest/{Number(number)}";
    }

    public async Task<PullRequestRef?> FindOpenPullRequestAsync(RemoteRepository repository, string branch, CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        var stdout = await RunAsync(ado,
            ["repos", "pr", "list", "--project", Value(ado.Project!), "--repository", Value(ado.Name), "--source-branch", Branch(branch),
             "--status", "active"], cancellationToken).ConfigureAwait(false);
        return Parse<List<PullRequest>>(stdout).Select(pr => new PullRequestRef(pr.PullRequestId, PullRequestUrl(ado, pr.PullRequestId)))
            .FirstOrDefault();
    }

    /// <summary>
    /// The active pull request of <paramref name="source"/> into <paramref name="target"/>, or <c>null</c>: the first that
    /// <c>az repos pr list</c> gives, as <c>branch_to_pr.py</c> reads it (ticket 39).
    /// </summary>
    public async Task<OpenPullRequest?> OpenPullRequestAsync(RemoteRepository repository, string source, string target,
        CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        var stdout = await RunAsync(ado,
            ["repos", "pr", "list", "--project", Value(ado.Project!), "--repository", Value(ado.Name), "--source-branch", Branch(source),
             "--target-branch", Branch(target), "--status", "active"], cancellationToken).ConfigureAwait(false);
        return stdout.Trim().Length == 0
            ? null
            : Parse<List<PullRequest>>(stdout)
                .Select(pr => new OpenPullRequest(pr.PullRequestId, PullRequestUrl(ado, pr.PullRequestId), pr.IsDraft, pr.Title, pr.Description ?? ""))
                .FirstOrDefault();
    }

    public async Task<PullRequestRef> CreateDraftPullRequestAsync(RemoteRepository repository, string startBranch, string branch, string subject,
        string body, string jobFolder, CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        var stdout = await WithDescriptionFileAsync(Description(masker.Mask(body), jobFolder), file => RunAsync(ado,
            ["repos", "pr", "create", "--draft", "true", "--project", Value(ado.Project!), "--repository", Value(ado.Name),
             "--source-branch", Branch(branch), "--target-branch", Branch(startBranch), "--title", Value(subject), "--description", $"@{file}"],
            cancellationToken)).ConfigureAwait(false);
        var number = Parse<PullRequest>(stdout).PullRequestId;
        return new PullRequestRef(number, PullRequestUrl(ado, number));
    }

    public Task UpdatePullRequestAsync(RemoteRepository repository, int number, string subject, string body, string jobFolder,
        CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        return WithDescriptionFileAsync(Description(masker.Mask(body), jobFolder), file => RunAsync(ado,
            ["repos", "pr", "update", "--id", Number(number), "--title", Value(subject), "--description", $"@{file}"], cancellationToken));
    }

    public async Task<PullRequestStatus> PullRequestStatusAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        var stdout = await RunAsync(ado, ["repos", "pr", "show", "--id", Number(number)], cancellationToken).ConfigureAwait(false);
        var pr = Parse<PullRequest>(stdout);
        var state = pr.Status switch
        {
            "active" => PullRequestState.Open,
            "completed" => PullRequestState.Merged,
            _ => PullRequestState.Closed,
        };
        // An active pull request has a lastMergeCommit too, the merge Azure DevOps prepares
        // (Fixtures/az/pr-show-active.json): it is the merge commit only once completed.
        return new PullRequestStatus(state, state == PullRequestState.Merged ? pr.LastMergeCommit?.CommitId : null);
    }

    public Task ClosePullRequestAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        return RunAsync(ado, ["repos", "pr", "update", "--id", Number(number), "--status", "abandoned"], cancellationToken);
    }

    public async Task LinkWorkItemsAsync(RemoteRepository repository, int number, IReadOnlyList<int> workItemIds,
        CancellationToken cancellationToken = default)
    {
        var ado = Checked(repository);
        if (workItemIds.Count == 0)
            return;
        // `pr work-item add` only adds the pull request as an ArtifactLink relation of each work item
        // (Fixtures/az/README.md): no field of a work item is written (§1 non-goal).
        await RunAsync(ado, ["repos", "pr", "work-item", "add", "--id", Number(number), "--work-items", .. workItemIds.Select(Number)],
            cancellationToken).ConfigureAwait(false);
    }

    // --- the project, for jidota workitems target (ticket 40) ------------------------------------------------------------
    //
    // The calls of workitems.py, argv for argv, each ending with `--org https://dev.azure.com/<org> -o json`. They return the
    // standard output as az printed it: target.json carries these answers as they are, so WorkItems/ reads them the way the
    // script's json.loads did. They only read; a failure after the retries throws CliFailureException with the script's
    // message, `az <first three arguments> failed: <stderr or stdout>`, which target.json may carry (Invariant 12). The §1
    // non-goal (nothing read from a work item) is about the job loop: these are the workitems skill's own reads (§4).

    /// <summary><c>az devops project show --query capabilities.processTemplate.templateName</c>: the process name, as JSON.</summary>
    public Task<string> ProcessTemplateAsync(string organisation, string project, CancellationToken cancellationToken = default) =>
        ReadAsync(organisation, ["devops", "project", "show", "--project", Value(project), "--query", "capabilities.processTemplate.templateName"],
            cancellationToken);

    /// <summary>The work item types of the project (<c>wit/workItemTypes</c>, API 7.1).</summary>
    public Task<string> WorkItemTypesAsync(string organisation, string project, CancellationToken cancellationToken = default) =>
        ReadAsync(organisation, ["devops", "invoke", "--area", "wit", "--resource", "workItemTypes", "--route-parameters", $"project={project}",
            "--api-version", "7.1"], cancellationToken);

    /// <summary>The fields of one work item type with their allowed values (<c>wit/workItemTypesField</c>, API 7.1).</summary>
    public Task<string> WorkItemTypeFieldsAsync(string organisation, string project, string type, CancellationToken cancellationToken = default) =>
        ReadAsync(organisation, ["devops", "invoke", "--area", "wit", "--resource", "workItemTypesField", "--route-parameters", $"project={project}",
            $"type={type}", "--query-parameters", "$expand=allowedValues", "--api-version", "7.1"], cancellationToken);

    /// <summary><c>az boards area project list --depth 4</c>: the area tree.</summary>
    public Task<string> AreasAsync(string organisation, string project, CancellationToken cancellationToken = default) =>
        ReadAsync(organisation, ["boards", "area", "project", "list", "--project", Value(project), "--depth", "4"], cancellationToken);

    /// <summary><c>az boards iteration project list --depth 4</c>: the iteration tree.</summary>
    public Task<string> IterationsAsync(string organisation, string project, CancellationToken cancellationToken = default) =>
        ReadAsync(organisation, ["boards", "iteration", "project", "list", "--project", Value(project), "--depth", "4"], cancellationToken);

    /// <summary><c>az boards query --wiql &lt;wiql&gt;</c>: the work items a WIQL query selects, with their fields.</summary>
    public Task<string> QueryAsync(string organisation, string project, string wiql, CancellationToken cancellationToken = default) =>
        ReadAsync(organisation, ["boards", "query", "--wiql", Value(wiql), "--project", Value(project)], cancellationToken);

    // --- the work items, for jidota workitems create (ticket 41) ---------------------------------------------------------
    //
    // The two writes of workitems.py create. The commands are built here, and shown as they are by --dry-run: every value of
    // an item reaches az through a file (`@<path>`), never as an argument, so no HTML is ever read by a shell (§9.2), and no
    // tag is ever set. Each runs once, never retried: a create or a link whose answer is lost may have been made, and a
    // second attempt would make a duplicate (as for issues, ticket 38); create resumes from created.json instead.

    /// <summary>
    /// <c>az boards work-item create</c> of one item: its title, description and each field value read from a file, the area
    /// and iteration when the plan names them.
    /// </summary>
    public static string[] CreateWorkItemCommand(string type, string project, string titleFile, string descriptionFile, string? area,
        string? iteration, IReadOnlyList<(string Field, string File)> fields)
    {
        List<string> command = ["az", "boards", "work-item", "create", "--type", type, "--project", project,
            "--title", $"@{titleFile}", "--description", $"@{descriptionFile}"];
        if (area is not null)
            command.AddRange(["--area", area]);
        if (iteration is not null)
            command.AddRange(["--iteration", iteration]);
        if (fields.Count > 0)
            command.AddRange(["--fields", .. fields.Select(f => $"{f.Field}=@{f.File}")]);
        return [.. command];
    }

    /// <summary><c>az boards work-item relation add</c>: a parent, predecessor or successor link of the item <paramref name="id"/>.</summary>
    public static string[] AddRelationCommand(string id, string relationType, string targetId) =>
        ["az", "boards", "work-item", "relation", "add", "--id", id, "--relation-type", relationType, "--target-id", targetId];

    /// <summary>
    /// Runs a command of <see cref="CreateWorkItemCommand"/> or <see cref="AddRelationCommand"/> once, with the organisation and
    /// JSON output; its standard output. A failure throws <see cref="CliFailureException"/> with the script's message,
    /// <c>az &lt;first three arguments&gt; failed: &lt;stderr or stdout&gt;</c>.
    /// </summary>
    public async Task<string> RunOnceAsync(string organisation, IReadOnlyList<string> command, CancellationToken cancellationToken = default)
    {
        if (command.Count == 0 || command[0] != Az)
            throw new ArgumentException("not an az command", nameof(command));
        string[] arguments = [.. command.Skip(1)];
        var outcome = await retry.RunOnceAsync(
            new ProcessRequest(Az, [.. arguments, "--org", $"https://dev.azure.com/{Value(organisation)}", "-o", "json"]) { Environment = Utf8Output },
            cancellationToken).ConfigureAwait(false);
        return outcome.Failure is { } failure ? throw new CliFailureException(Failed(failure, arguments, outcome.Result)) : outcome.Result.Stdout;
    }

    // az is a Python program: without it, its output is in the console code page on Windows. workitems.py set it for the az
    // it started, as fetch_source.py does (ticket 36).
    private static readonly Dictionary<string, string?> Utf8Output = new() { ["PYTHONIOENCODING"] = "utf-8" };

    // run() of factory.py: `<first four words of the command> failed: <stderr, else stdout>`.
    private static CliFailure Failed(CliFailure failure, string[] arguments, ProcessResult result)
    {
        var detail = result.Stderr.Trim() is { Length: > 0 } stderr ? stderr : result.Stdout.Trim();
        return failure with { Message = $"az {string.Join(' ', arguments.Take(3))} failed: {detail}" };
    }

    private async Task<string> ReadAsync(string organisation, string[] arguments, CancellationToken cancellationToken)
    {
        var outcome = await retry.RunAsync(
            new ProcessRequest(Az, [.. arguments, "--org", $"https://dev.azure.com/{Value(organisation)}", "-o", "json"]) { Environment = Utf8Output },
            cancellationToken).ConfigureAwait(false);
        return outcome.Failure is { } failure ? throw new CliFailureException(Failed(failure, arguments, outcome.Result)) : outcome.Result.Stdout;
    }

    // Every command ends with the organisation and JSON output.
    private async Task<string> RunAsync(RemoteRepository ado, string[] arguments, CancellationToken cancellationToken)
    {
        var outcome = await retry.RunAsync(
            new ProcessRequest(Az, [.. arguments, "--organization", $"https://dev.azure.com/{Value(ado.Owner)}", "-o", "json"]),
            cancellationToken).ConfigureAwait(false);
        return outcome.Failure is { } failure ? throw new CliFailureException(failure) : outcome.Result.Stdout;
    }

    // Text goes through a file, never as an argument (§9.2): the description is written here, so no
    // caller can pass it any other way. It is masked before it is cut to fit (ticket 14): a secret cut
    // in two by the limit would no longer match. The file is removed once az has read it.
    private static async Task<T> WithDescriptionFileAsync<T>(string description, Func<string, Task<T>> run)
    {
        var file = Path.Combine(Path.GetTempPath(), $"jidota-pr-{Guid.NewGuid():N}.md");
        await File.WriteAllTextAsync(file, description, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
        try
        {
            return await run(file).ConfigureAwait(false);
        }
        finally
        {
            File.Delete(file);
        }
    }

    private static T Parse<T>(string stdout)
    {
        try
        {
            return JsonSerializer.Deserialize<T>(stdout, Json)
                   ?? throw new CliFailureException(new CliFailure(CliFailureKind.Failed, "az gave no JSON"));
        }
        catch (JsonException e)
        {
            throw new CliFailureException(new CliFailure(CliFailureKind.Failed, $"az gave unreadable JSON: {e.Message}"));
        }
    }

    private static RemoteRepository Checked(RemoteRepository repository) =>
        repository.Kind == HostKind.AzureDevOps && repository.Project is not null
            ? repository
            : throw new ArgumentException($"{repository.Key} is not an Azure DevOps repository", nameof(repository));

    // az reads a value starting with "@" as a file to load and one starting with "-" as an option:
    // a name or title from a ticket must be neither (§9.2).
    private static string Value(string value) =>
        value.Length > 0 && value[0] is not ('@' or '-')
            ? value
            : throw new ArgumentException($"'{value}' starts with '@' or '-', which az would not read as a value", nameof(value));

    private static string Branch(string branch) =>
        GitRefName.Validate(branch) is { } reason ? throw new ArgumentException(reason, nameof(branch)) : Value(branch);

    private static string Number(int number) =>
        number > 0 ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(number), number, "an Azure DevOps id is positive");

    // The JSON of az, as recorded in tests/Jidota.Tests/Fixtures/az/.
    private sealed record PullRequest(
        int PullRequestId, string? Status, CommitRef? LastMergeCommit, bool? IsDraft = null, string? Title = null, string? Description = null);

    private sealed record CommitRef(string CommitId);
}
