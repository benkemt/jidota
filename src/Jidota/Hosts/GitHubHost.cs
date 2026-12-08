using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Jidota.Hosts;

/// <summary>The GitHub Project of <c>config.json</c>, <c>owner/number</c> (ticket 04).</summary>
internal sealed partial record GitHubProject(string Owner, int Number)
{
    [GeneratedRegex(@"^([A-Za-z0-9][A-Za-z0-9-]*)/([1-9][0-9]*)$")]
    private static partial Regex Shape();

    public static GitHubProject Parse(string value) =>
        Shape().Match(value.Trim()) is { Success: true } m
            ? new GitHubProject(m.Groups[1].Value, int.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture))
            : throw new ArgumentException($"project '{value}' is not <owner>/<number>, e.g. benkemt/2", nameof(value));

    public override string ToString() => $"{Owner}/{Number}";
}

/// <summary>The single-select Status field of the Project: its id and the id of each option, by name.</summary>
internal sealed record ProjectStatusField(string FieldId, IReadOnlyDictionary<string, string> OptionIds);

/// <summary>
/// An option of a single-select field as the GraphQL API holds it. <paramref name="Id"/> is <c>null</c>
/// for an option to create; an existing option is sent back with its id, which keeps the value of
/// every item set to it (ticket 13).
/// </summary>
/// <param name="Color">One of <c>GRAY</c>, <c>BLUE</c>, <c>GREEN</c>, <c>YELLOW</c>, <c>ORANGE</c>, <c>RED</c>, <c>PINK</c>, <c>PURPLE</c>.</param>
internal sealed record SingleSelectOption(string? Id, string Name, string Color, string Description);

/// <summary>What an item of the Project holds: an issue, a pull request or a draft issue.</summary>
/// <param name="Type"><c>Issue</c>, <c>PullRequest</c> or <c>DraftIssue</c>, as <c>gh</c> gives it.</param>
/// <param name="Repository"><c>owner/repo</c>; <c>null</c> for a draft issue.</param>
internal sealed record ProjectItemContent(string Type, int? Number, string Title, string Body, string? Url, string? Repository);

/// <summary>An item of the Project; <paramref name="Status"/> is <c>null</c> when the item has none.</summary>
internal sealed record ProjectItem(string Id, string? Status, ProjectItemContent Content);

/// <summary>An issue; <paramref name="State"/> is <c>OPEN</c> or <c>CLOSED</c>.</summary>
internal sealed record GitHubIssue(int Number, string Title, string Body, string State, string Url);

/// <summary>A pull request: number and URL.</summary>
internal sealed record PullRequestRef(int Number, string Url);

/// <summary>
/// The open pull request of a source branch into a destination branch, with what the branch-to-pr skill shows of it
/// (ticket 39): <paramref name="Draft"/> and <paramref name="Title"/> as the host gives them, <c>null</c> when it gives none.
/// </summary>
internal sealed record OpenPullRequest(int Number, string Url, bool? Draft, string? Title, string Body);

internal enum PullRequestState
{
    Open,
    Merged,
    Closed,
}

/// <summary>The state of a pull request and, once merged, its merge commit.</summary>
internal sealed record PullRequestStatus(PullRequestState State, string? MergeCommit);

/// <summary>
/// Every <c>gh</c> call of jidota (ARCHITECTURE.md §4 <c>Hosts/GitHub</c>, ticket 09): the Project and its
/// Status, issues and sub-issues, draft pull requests. Each method throws <see cref="CliFailureException"/>
/// with the typed failure of ticket 07 after the retries; what to do next is the caller's.
/// </summary>
/// <remarks>
/// A pull request is opened as a draft, and no method marks one ready, approves or merges it
/// (Invariant 2): those stay human.
/// </remarks>
internal interface IGitHubHost
{
    /// <summary>
    /// The node id of the Project, which <see cref="WriteStatusAsync"/> needs: <c>gh project view</c> is
    /// the only <c>gh project</c> command that gives it (neither the field list nor the item list holds it).
    /// </summary>
    Task<string> ProjectIdAsync(GitHubProject project, CancellationToken cancellationToken = default);

    /// <summary>The Status field and its option ids; <c>null</c> when the Project has no single-select Status.</summary>
    Task<ProjectStatusField?> StatusFieldAsync(GitHubProject project, CancellationToken cancellationToken = default);

    /// <summary>
    /// The options of a single-select field with their color and description, which <c>gh project
    /// field-list</c> does not give and <see cref="UpdateSingleSelectOptionsAsync"/> must send back.
    /// </summary>
    Task<IReadOnlyList<SingleSelectOption>> SingleSelectOptionsAsync(string fieldId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the options of a single-select field with <paramref name="options"/> (GraphQL
    /// <c>updateProjectV2Field</c>): the list is the whole new list, so every existing option must be in
    /// it, with its id. Throws when an existing option comes back with another id.
    /// </summary>
    Task UpdateSingleSelectOptionsAsync(string fieldId, IReadOnlyList<SingleSelectOption> options, CancellationToken cancellationToken = default);

    /// <summary>Every item of the Project with its Status.</summary>
    Task<IReadOnlyList<ProjectItem>> ItemsAsync(GitHubProject project, CancellationToken cancellationToken = default);

    /// <summary>Sets the single-select option <paramref name="optionId"/> of <paramref name="fieldId"/> on an item.</summary>
    Task WriteStatusAsync(string projectId, string itemId, string fieldId, string optionId, CancellationToken cancellationToken = default);

    Task<GitHubIssue> IssueAsync(string repository, int number, CancellationToken cancellationToken = default);

    /// <summary>The sub-issues of a spec issue, at most 100 (one page).</summary>
    Task<IReadOnlyList<GitHubIssue>> SubIssuesAsync(string repository, int number, CancellationToken cancellationToken = default);

    /// <summary>The open pull request whose head is <paramref name="branch"/>, or <c>null</c>.</summary>
    Task<PullRequestRef?> FindOpenPullRequestAsync(string repository, string branch, CancellationToken cancellationToken = default);

    /// <summary>Opens a draft pull request of <paramref name="branch"/> into <paramref name="startBranch"/>.</summary>
    Task<PullRequestRef> CreateDraftPullRequestAsync(string repository, string startBranch, string branch, string subject, string body,
        CancellationToken cancellationToken = default);

    /// <summary>Sets the title and the description of a pull request.</summary>
    Task UpdatePullRequestAsync(string repository, int number, string subject, string body, CancellationToken cancellationToken = default);

    Task<PullRequestStatus> PullRequestStatusAsync(string repository, int number, CancellationToken cancellationToken = default);

    /// <summary>Closes a pull request without merging it (cancel of a job, §4).</summary>
    Task ClosePullRequestAsync(string repository, int number, CancellationToken cancellationToken = default);
}

internal sealed partial class GitHubHost(CliRetry retry, Recording.ISecretMasker masker) : IGitHubHost
{
    private const string Gh = "gh";

    /// <summary>The fix of a missing <c>project</c> scope (§11 Traps), given with the error.</summary>
    public const string ScopeHint = "gh auth refresh -s project";

    /// <summary>
    /// First <c>--limit</c> of the item list. <c>gh</c> stops at 30 items by default (<c>gh project
    /// item-list --help</c>, gh 2.83.0), which would hide the rest of the Project. The architecture gives
    /// no size: if the Project holds more than this, the list is read again with its <c>totalCount</c>,
    /// so the whole Project is always read.
    /// </summary>
    internal const int FirstItemsLimit = 1000;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$")]
    private static partial Regex RepositoryShape();

    /// <summary>Whether <paramref name="repository"/> is <c>owner/repo</c>, as every method taking a repository requires.</summary>
    public static bool IsRepository(string repository) =>
        RepositoryShape().IsMatch(repository) && !repository.Split('/')[1].StartsWith('.');

    public async Task<string> ProjectIdAsync(GitHubProject project, CancellationToken cancellationToken = default)
    {
        var view = await ProjectAsync<ProjectView>(
            ["project", "view", Number(project), "--owner", project.Owner, "--format", "json"], cancellationToken).ConfigureAwait(false);
        return view.Id;
    }

    public async Task<ProjectStatusField?> StatusFieldAsync(GitHubProject project, CancellationToken cancellationToken = default)
    {
        var list = await ProjectAsync<FieldList>(
            ["project", "field-list", Number(project), "--owner", project.Owner, "--format", "json"], cancellationToken).ConfigureAwait(false);
        var status = list.Fields.FirstOrDefault(f => f.Name == "Status" && f.Type == "ProjectV2SingleSelectField");
        return status is null
            ? null
            : new ProjectStatusField(status.Id, (status.Options ?? []).ToDictionary(o => o.Name, o => o.Id));
    }

    // node(id:) of the field: gh project field-list gives the options' ids and names only.
    internal const string OptionsQuery =
        "query($fieldId: ID!) { node(id: $fieldId) { ... on ProjectV2SingleSelectField { options { id name color description } } } }";

    // The options given replace the field's options: an option sent without its id is a new option,
    // and an existing one left out is deleted with the value of every item set to it.
    internal const string UpdateOptionsMutation =
        "mutation($fieldId: ID!, $options: [ProjectV2SingleSelectFieldOptionInput!]) { " +
        "updateProjectV2Field(input: { fieldId: $fieldId, singleSelectOptions: $options }) { " +
        "projectV2Field { ... on ProjectV2SingleSelectField { options { id name color description } } } } }";

    public async Task<IReadOnlyList<SingleSelectOption>> SingleSelectOptionsAsync(string fieldId, CancellationToken cancellationToken = default)
    {
        // The field id is a GraphQL variable, never spliced into the query.
        var response = await ProjectAsync<GraphQlResponse<OptionsData>>(
            ["api", "graphql", "-f", $"query={OptionsQuery}", "-f", $"fieldId={fieldId}"], cancellationToken).ConfigureAwait(false);
        return response.Data?.Node?.Options
               ?? throw new CliFailureException(new CliFailure(CliFailureKind.NotFound, $"field {fieldId} is not a single-select field of a Project"));
    }

    public async Task UpdateSingleSelectOptionsAsync(string fieldId, IReadOnlyList<SingleSelectOption> options, CancellationToken cancellationToken = default)
    {
        // A list of objects cannot be passed with -f / -F: the whole request goes through a file (--input).
        var request = JsonSerializer.Serialize(new
        {
            query = UpdateOptionsMutation,
            variables = new { fieldId, options = options.Select(o => new OptionInput(o.Id, o.Name, o.Color, o.Description)) },
        }, RequestJson);
        var response = await WithTextFileAsync(request, ".json", file => ProjectAsync<GraphQlResponse<UpdateData>>(
            ["api", "graphql", "--input", file], cancellationToken)).ConfigureAwait(false);

        // An existing option that comes back with another id has lost the items set to it: said loudly,
        // never taken as a success (ARCHITECTURE.md §11, To verify).
        var after = response.Data?.UpdateProjectV2Field?.ProjectV2Field?.Options ?? [];
        var lost = options.Where(o => o.Id is not null && !after.Any(a => a.Id == o.Id && a.Name == o.Name)).Select(o => o.Name).ToList();
        if (lost.Count > 0)
            throw new CliFailureException(new CliFailure(CliFailureKind.Failed,
                $"updateProjectV2Field did not keep the id of the option(s) {string.Join(", ", lost)}: items set to them may have lost their value"));
    }

    public async Task<IReadOnlyList<ProjectItem>> ItemsAsync(GitHubProject project, CancellationToken cancellationToken = default)
    {
        var list = await ItemListAsync(project, FirstItemsLimit, cancellationToken).ConfigureAwait(false);
        if (list.TotalCount > list.Items.Count)
            list = await ItemListAsync(project, list.TotalCount, cancellationToken).ConfigureAwait(false);

        return list.Items
            .Select(i => new ProjectItem(i.Id, i.Status, new ProjectItemContent(
                i.Content.Type, i.Content.Number, i.Content.Title ?? "", i.Content.Body ?? "", i.Content.Url, i.Content.Repository)))
            .ToList();
    }

    public Task WriteStatusAsync(string projectId, string itemId, string fieldId, string optionId, CancellationToken cancellationToken = default) =>
        ProjectAsync<JsonElement>(
            ["project", "item-edit", "--id", itemId, "--project-id", projectId, "--field-id", fieldId,
             "--single-select-option-id", optionId, "--format", "json"], cancellationToken);

    public async Task<GitHubIssue> IssueAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        var stdout = await RunAsync(["issue", "view", Number(number), "-R", Checked(repository), "--json", "number,title,body,state,url"],
            cancellationToken).ConfigureAwait(false);
        var issue = Parse<IssueView>(stdout);
        return new GitHubIssue(issue.Number, issue.Title, issue.Body ?? "", issue.State, issue.Url);
    }

    public async Task<IReadOnlyList<GitHubIssue>> SubIssuesAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        // The repository goes into a REST path: only owner/repo is accepted, never "..".
        var stdout = await RunAsync(["api", $"repos/{Checked(repository)}/issues/{Number(number)}/sub_issues?per_page=100"],
            cancellationToken).ConfigureAwait(false);
        // REST gives "open" / "closed"; upper-cased to match gh issue view.
        return Parse<List<RestIssue>>(stdout)
            .Select(i => new GitHubIssue(i.Number, i.Title, i.Body ?? "", i.State.ToUpperInvariant(), i.HtmlUrl))
            .ToList();
    }

    public async Task<PullRequestRef?> FindOpenPullRequestAsync(string repository, string branch, CancellationToken cancellationToken = default)
    {
        var stdout = await RunAsync(
            ["pr", "list", "-R", Checked(repository), "--head", Branch(branch), "--state", "open", "--json", "number,url"],
            cancellationToken).ConfigureAwait(false);
        return Parse<List<PullRequestRef>>(stdout).FirstOrDefault();
    }

    /// <summary>
    /// The open pull request of <paramref name="head"/> into <paramref name="baseBranch"/>, or <c>null</c>: the first that
    /// <c>gh pr list</c> gives, as <c>branch_to_pr.py</c> reads it (ticket 39).
    /// </summary>
    public async Task<OpenPullRequest?> OpenPullRequestAsync(string repository, string head, string baseBranch, CancellationToken cancellationToken = default)
    {
        var stdout = await RunAsync(
            ["pr", "list", "-R", Checked(repository), "--head", Branch(head), "--base", Branch(baseBranch), "--state", "open",
             "--json", "number,url,isDraft,title,body"], cancellationToken).ConfigureAwait(false);
        return stdout.Trim().Length == 0
            ? null
            : Parse<List<PullRequestListed>>(stdout).Select(pr => new OpenPullRequest(pr.Number, pr.Url, pr.IsDraft, pr.Title, pr.Body ?? ""))
                .FirstOrDefault();
    }

    public async Task<PullRequestRef> CreateDraftPullRequestAsync(string repository, string startBranch, string branch, string subject, string body,
        CancellationToken cancellationToken = default)
    {
        var stdout = await WithBodyFileAsync(body, file => RunAsync(
            ["pr", "create", "-R", Checked(repository), "--draft", "--base", Branch(startBranch), "--head", Branch(branch),
             "--title", subject, "--body-file", file], cancellationToken)).ConfigureAwait(false);
        return CreatedPullRequest(stdout);
    }

    public Task UpdatePullRequestAsync(string repository, int number, string subject, string body, CancellationToken cancellationToken = default) =>
        WithBodyFileAsync(body, file => RunAsync(
            ["pr", "edit", Number(number), "-R", Checked(repository), "--title", subject, "--body-file", file], cancellationToken));

    public async Task<PullRequestStatus> PullRequestStatusAsync(string repository, int number, CancellationToken cancellationToken = default)
    {
        var stdout = await RunAsync(["pr", "view", Number(number), "-R", Checked(repository), "--json", "state,mergeCommit"],
            cancellationToken).ConfigureAwait(false);
        var view = Parse<PullRequestView>(stdout);
        var state = view.State switch
        {
            "OPEN" => PullRequestState.Open,
            "MERGED" => PullRequestState.Merged,
            "CLOSED" => PullRequestState.Closed,
            _ => throw new CliFailureException(new CliFailure(CliFailureKind.Failed, $"gh pr view gave the unknown state '{view.State}'")),
        };
        return new PullRequestStatus(state, view.MergeCommit?.Oid);
    }

    public Task ClosePullRequestAsync(string repository, int number, CancellationToken cancellationToken = default) =>
        RunAsync(["pr", "close", Number(number), "-R", Checked(repository)], cancellationToken);

    /// <summary>
    /// The URL is the last line <c>gh pr create</c> writes to standard output (as <c>factory.py</c> reads
    /// it): a line before it, a warning, is not the URL. The number ends the URL.
    /// </summary>
    internal static PullRequestRef CreatedPullRequest(string stdout)
    {
        var url = stdout.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0) ?? "";
        return Uri.TryCreate(url, UriKind.Absolute, out var uri)
               && int.TryParse(uri.AbsolutePath.TrimEnd('/').Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture, out var number)
            ? new PullRequestRef(number, url)
            : throw new CliFailureException(new CliFailure(CliFailureKind.Failed, $"gh pr create gave no pull request URL: '{url}'"));
    }

    /// <summary>
    /// A failure of a <c>gh project</c> command whose message mentions a scope: <c>gh</c> needs the
    /// <c>project</c> scope for every Project command (§11), so the fix is given with the error.
    /// </summary>
    internal static CliFailure WithScopeHint(CliFailure failure) =>
        failure.Message.Contains("scope", StringComparison.OrdinalIgnoreCase)
            ? failure with { Message = $"{failure.Message}\nThe gh session needs the project scope: run `{ScopeHint}`." }
            : failure;

    private Task<ItemList> ItemListAsync(GitHubProject project, int limit, CancellationToken cancellationToken) =>
        ProjectAsync<ItemList>(
            ["project", "item-list", Number(project), "--owner", project.Owner, "--limit", Number(limit), "--format", "json"], cancellationToken);

    private async Task<T> ProjectAsync<T>(string[] arguments, CancellationToken cancellationToken)
    {
        var outcome = await retry.RunAsync(new ProcessRequest(Gh, arguments), cancellationToken).ConfigureAwait(false);
        if (outcome.Failure is { } failure)
            throw new CliFailureException(WithScopeHint(failure));
        return Parse<T>(outcome.Result.Stdout);
    }

    private async Task<string> RunAsync(string[] arguments, CancellationToken cancellationToken)
    {
        var outcome = await retry.RunAsync(new ProcessRequest(Gh, arguments), cancellationToken).ConfigureAwait(false);
        return outcome.Failure is { } failure ? throw new CliFailureException(failure) : outcome.Result.Stdout;
    }

    // Text goes through a file, never as an argument (§9.2): the body is written here, so no caller
    // can pass it any other way, and masked here, so no secret is published (ticket 14, Invariant 11).
    // The file is removed once gh has read it.
    private Task<T> WithBodyFileAsync<T>(string body, Func<string, Task<T>> run) => WithTextFileAsync(masker.Mask(body), ".md", run);

    private static async Task<T> WithTextFileAsync<T>(string text, string extension, Func<string, Task<T>> run)
    {
        var file = Path.Combine(Path.GetTempPath(), $"jidota-gh-{Guid.NewGuid():N}{extension}");
        await File.WriteAllTextAsync(file, text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(false);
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
                   ?? throw new CliFailureException(new CliFailure(CliFailureKind.Failed, "gh gave no JSON"));
        }
        catch (JsonException e)
        {
            throw new CliFailureException(new CliFailure(CliFailureKind.Failed, $"gh gave unreadable JSON: {e.Message}"));
        }
    }

    // owner/repo is passed after -R or in a REST path: anything else is refused before gh runs (§9.2).
    private static string Checked(string repository) =>
        IsRepository(repository)
            ? repository
            : throw new ArgumentException($"repository '{repository}' is not <owner>/<repo>", nameof(repository));

    private static string Branch(string branch) =>
        GitRefName.Validate(branch) is { } reason ? throw new ArgumentException(reason, nameof(branch)) : branch;

    private static string Number(GitHubProject project) => Number(project.Number);

    private static string Number(int number) =>
        number > 0 ? number.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : throw new ArgumentOutOfRangeException(nameof(number), number, "a GitHub number is positive");

    // The JSON of gh, as recorded in tests/Jidota.Tests/Fixtures/gh/.
    private sealed record ProjectView(string Id);

    private sealed record FieldList(List<Field> Fields);

    private sealed record Field(string Id, string Name, string Type, List<FieldOption>? Options);

    private sealed record FieldOption(string Id, string Name);

    private sealed record ItemList(List<Item> Items, int TotalCount);

    private sealed record Item(string Id, string? Status, ItemContent Content);

    private sealed record ItemContent(string Type, int? Number, string? Title, string? Body, string? Url, string? Repository);

    private sealed record IssueView(int Number, string Title, string? Body, string State, string Url);

    private sealed record RestIssue(
        int Number,
        string Title,
        string? Body,
        string State,
        [property: JsonPropertyName("html_url")] string HtmlUrl);

    private sealed record PullRequestView(string State, MergeCommitRef? MergeCommit);

    private sealed record PullRequestListed(int Number, string Url, bool? IsDraft, string? Title, string? Body);

    private sealed record MergeCommitRef(string Oid);

    private sealed record GraphQlResponse<T>(T? Data);

    private sealed record OptionsData(OptionsNode? Node);

    private sealed record OptionsNode(List<SingleSelectOption>? Options);

    private sealed record UpdateData(UpdatedField? UpdateProjectV2Field);

    private sealed record UpdatedField(OptionsNode? ProjectV2Field);

    // The id is left out of a new option rather than sent as null.
    private sealed record OptionInput(
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Id,
        string Name,
        string Color,
        string Description);

    private static readonly JsonSerializerOptions RequestJson = new(JsonSerializerDefaults.Web);
}
