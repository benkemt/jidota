using Jidota.Hosts;

namespace Jidota.Tests.Jobs;

// The PR hosts in memory, shared by the delivery tests (ticket 24) and the job result tests (ticket 25).

/// <summary>The PR calls of <c>gh</c>, in memory; the Project calls are FakeProject's.</summary>
internal sealed class FakeGitHubPullRequests : IGitHubHost
{
    public List<(string Repo, string Base, string Head, string Subject, string Body)> Created { get; } = [];
    public List<(string Repo, int Number, string Subject, string Body)> Updated { get; } = [];
    private readonly Dictionary<string, PullRequestRef> _open = [];

    /// <summary>What <see cref="PullRequestStatusAsync"/> answers, per repository and number; open when not set.</summary>
    public Dictionary<(string Repo, int Number), PullRequestStatus> States { get; } = [];

    public Task<PullRequestRef?> FindOpenPullRequestAsync(string repository, string branch, CancellationToken cancellationToken = default) =>
        Task.FromResult(_open.GetValueOrDefault($"{repository}:{branch}"));

    public Task<PullRequestRef> CreateDraftPullRequestAsync(string repository, string startBranch, string branch, string subject, string body,
        CancellationToken cancellationToken = default)
    {
        Created.Add((repository, startBranch, branch, subject, body));
        var pr = new PullRequestRef(17, $"https://github.com/{repository}/pull/17");
        _open[$"{repository}:{branch}"] = pr;
        return Task.FromResult(pr);
    }

    public Task UpdatePullRequestAsync(string repository, int number, string subject, string body, CancellationToken cancellationToken = default)
    {
        Updated.Add((repository, number, subject, body));
        return Task.CompletedTask;
    }

    public Task<PullRequestStatus> PullRequestStatusAsync(string repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult(States.GetValueOrDefault((repository, number), new PullRequestStatus(PullRequestState.Open, null)));

    public Task<string> ProjectIdAsync(GitHubProject project, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<ProjectStatusField?> StatusFieldAsync(GitHubProject project, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<SingleSelectOption>> SingleSelectOptionsAsync(string fieldId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task UpdateSingleSelectOptionsAsync(string fieldId, IReadOnlyList<SingleSelectOption> options, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<ProjectItem>> ItemsAsync(GitHubProject project, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task WriteStatusAsync(string projectId, string itemId, string fieldId, string optionId, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<GitHubIssue> IssueAsync(string repository, int number, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task<IReadOnlyList<GitHubIssue>> SubIssuesAsync(string repository, int number, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ClosePullRequestAsync(string repository, int number, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}

/// <summary>The PR calls of <c>az</c>, in memory.</summary>
internal sealed class FakeAzureDevOps : IAzureDevOpsHost
{
    public List<(string Subject, string Body, string JobFolder)> Created { get; } = [];
    public List<(int Number, IReadOnlyList<int> Ids)> Linked { get; } = [];
    public bool FailLink { get; set; }

    /// <summary>What <see cref="PullRequestStatusAsync"/> answers, per number; active when not set.</summary>
    public Dictionary<int, PullRequestStatus> States { get; } = [];

    public string PullRequestUrl(RemoteRepository repository, int number) =>
        $"https://dev.azure.com/{repository.Owner}/{repository.Project}/_git/{repository.Name}/pullrequest/{number}";

    public Task<PullRequestRef?> FindOpenPullRequestAsync(RemoteRepository repository, string branch, CancellationToken cancellationToken = default) =>
        Task.FromResult<PullRequestRef?>(null);

    public Task<PullRequestRef> CreateDraftPullRequestAsync(RemoteRepository repository, string startBranch, string branch, string subject, string body,
        string jobFolder, CancellationToken cancellationToken = default)
    {
        Created.Add((subject, body, jobFolder));
        return Task.FromResult(new PullRequestRef(23, PullRequestUrl(repository, 23)));
    }

    public Task LinkWorkItemsAsync(RemoteRepository repository, int number, IReadOnlyList<int> workItemIds, CancellationToken cancellationToken = default)
    {
        if (FailLink)
            throw new CliFailureException(new CliFailure(CliFailureKind.Failed, "TF401019: the work item 1084 does not exist"));
        Linked.Add((number, workItemIds));
        return Task.CompletedTask;
    }

    public Task<PullRequestStatus> PullRequestStatusAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default) =>
        Task.FromResult(States.GetValueOrDefault(number, new PullRequestStatus(PullRequestState.Open, null)));

    public Task UpdatePullRequestAsync(RemoteRepository repository, int number, string subject, string body, string jobFolder, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    public Task ClosePullRequestAsync(RemoteRepository repository, int number, CancellationToken cancellationToken = default) => throw new NotSupportedException();
}
