using Jidota.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Hosts;

// Ticket 09. gh is never started: a fake runner answers with the outputs recorded in Fixtures/gh/.
[Trait("Category", "Unit")]
public sealed class GitHubHostTests
{
    private const string Repo = "benkemt/demo-app";
    private const string Branch = "factory/001-t1-first-job";
    private static readonly GitHubProject Project = new("benkemt", 2);

    private readonly FakeGh _gh = new();

    private GitHubHost Host => new(new CliRetry(_gh, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) }));

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "gh", name));

    [Fact]
    public async Task Each_operation_sends_the_argv_of_the_table()
    {
        _gh.Answer("project view", Fixture("project-view.json"));
        _gh.Answer("project field-list", Fixture("field-list.json"));
        _gh.Answer("project item-list", Fixture("item-list.json"));
        _gh.Answer("project item-edit", "{}");
        _gh.Answer("issue view", Fixture("issue-view.json"));
        _gh.Answer("api", Fixture("sub-issues.json"));
        _gh.Answer("pr list", Fixture("pr-list.json"));
        _gh.Answer("pr create", "https://github.com/benkemt/demo-app/pull/7\n");
        _gh.Answer("pr view", Fixture("pr-view-open.json"));

        await Host.ProjectIdAsync(Project);
        await Host.StatusFieldAsync(Project);
        await Host.ItemsAsync(Project);
        await Host.WriteStatusAsync("PVT_p", "PVTI_i", "PVTSSF_f", "8f4d7914");
        await Host.IssueAsync(Repo, 3);
        await Host.SubIssuesAsync(Repo, 1);
        await Host.FindOpenPullRequestAsync(Repo, Branch);
        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, "T1 - First job (#1)", "the body");
        await Host.UpdatePullRequestAsync(Repo, 7, "T1 - First job (#1)", "the body");
        await Host.PullRequestStatusAsync(Repo, 7);
        await Host.ClosePullRequestAsync(Repo, 7);

        string[][] expected =
        [
            ["project", "view", "2", "--owner", "benkemt", "--format", "json"],
            ["project", "field-list", "2", "--owner", "benkemt", "--format", "json"],
            ["project", "item-list", "2", "--owner", "benkemt", "--limit", "1000", "--format", "json"],
            ["project", "item-edit", "--id", "PVTI_i", "--project-id", "PVT_p", "--field-id", "PVTSSF_f", "--single-select-option-id", "8f4d7914", "--format", "json"],
            ["issue", "view", "3", "-R", Repo, "--json", "number,title,body,state,url"],
            ["api", $"repos/{Repo}/issues/1/sub_issues?per_page=100"],
            ["pr", "list", "-R", Repo, "--head", Branch, "--state", "open", "--json", "number,url"],
            ["pr", "create", "-R", Repo, "--draft", "--base", "main", "--head", Branch, "--title", "T1 - First job (#1)", "--body-file", "<file>"],
            ["pr", "edit", "7", "-R", Repo, "--title", "T1 - First job (#1)", "--body-file", "<file>"],
            ["pr", "view", "7", "-R", Repo, "--json", "state,mergeCommit"],
            ["pr", "close", "7", "-R", Repo],
        ];
        Assert.All(_gh.Calls, call => Assert.Equal("gh", call.FileName));
        Assert.Equal(expected.Select(a => string.Join(" | ", a)), _gh.Calls.Select(c => string.Join(" | ", c.Arguments)));
    }

    [Fact]
    public async Task A_pr_body_is_only_passed_through_a_file_removed_afterwards()
    {
        const string body = "## Proof\n\nA body with \"quotes\", `code` and --flags.\n";
        _gh.Answer("pr create", "https://github.com/benkemt/demo-app/pull/7\n");

        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, "T1 - First job (#1)", body);
        await Host.UpdatePullRequestAsync(Repo, 7, "T1 - First job (#1)", body);

        Assert.Equal(2, _gh.Calls.Count);
        Assert.All(_gh.Calls, call => Assert.DoesNotContain(call.Arguments, a => a.Contains("Proof", StringComparison.Ordinal)));
        Assert.Equal([body, body], _gh.BodyFiles.Select(f => f.Content));
        Assert.All(_gh.BodyFiles, f => Assert.False(File.Exists(f.Path)));
    }

    [Fact]
    public async Task No_method_can_mark_a_pr_ready_approve_or_merge()
    {
        var methods = typeof(IGitHubHost).GetMethods();
        Assert.DoesNotContain(methods, m => new[] { "Ready", "Approve", "Merge", "Review" }.Any(w => m.Name.Contains(w, StringComparison.Ordinal)));

        // Every pull request method, run: the only pr subcommands sent are these, and create is a draft.
        _gh.Answer("pr list", "[]");
        _gh.Answer("pr create", "https://github.com/benkemt/demo-app/pull/7\n");
        _gh.Answer("pr view", Fixture("pr-view-open.json"));
        await Host.FindOpenPullRequestAsync(Repo, Branch);
        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, "t", "b");
        await Host.UpdatePullRequestAsync(Repo, 7, "t", "b");
        await Host.PullRequestStatusAsync(Repo, 7);
        await Host.ClosePullRequestAsync(Repo, 7);

        Assert.Equal(["list", "create", "edit", "view", "close"], _gh.Calls.Select(c => c.Arguments[1]));
        Assert.Contains("--draft", _gh.Calls[1].Arguments);
        Assert.Equal(5, methods.Count(m => m.Name.Contains("PullRequest", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Field_list_gives_the_status_field_and_its_option_ids()
    {
        _gh.Answer("project field-list", Fixture("field-list.json"));

        var status = await Host.StatusFieldAsync(Project);

        Assert.NotNull(status);
        Assert.Equal("PVTSSF_lAHOAXMC3M4Bna5tzhl_oLw", status.FieldId);
        Assert.Equal(new Dictionary<string, string>
        {
            ["Todo"] = "f75ad846",
            ["Ready"] = "8f4d7914",
            ["In Progress"] = "47fc9ee4",
            ["Done"] = "98236657",
        }, status.OptionIds);
    }

    [Fact]
    public async Task Project_view_gives_the_project_id()
    {
        _gh.Answer("project view", Fixture("project-view.json"));

        Assert.Equal("PVT_kwHOAXMC3M4Bna5t", await Host.ProjectIdAsync(Project));
    }

    [Fact]
    public async Task Item_list_gives_each_item_with_its_status()
    {
        _gh.Answer("project item-list", Fixture("item-list.json"));

        var items = await Host.ItemsAsync(Project);

        Assert.Equal(["Ready", "In Progress", "Todo", "Done"], items.Select(i => i.Status));
        var first = items[0];
        Assert.Equal("PVTI_lAHOAXMC3M4Bna5tzhBYtEo", first.Id);
        Assert.Equal(new ProjectItemContent("Issue", 2, "Demo ticket 1", first.Content.Body,
            "https://github.com/benkemt/spec-demo/issues/2", "benkemt/spec-demo"), first.Content);
        Assert.StartsWith("```yaml\nid: T1\n", first.Content.Body);
    }

    [Fact]
    public async Task An_item_list_cut_by_the_limit_is_read_again_with_the_total_count()
    {
        _gh.Answer("project item-list 2 --owner benkemt --limit 1000", Fixture("item-list-truncated.json"));
        _gh.Answer("project item-list 2 --owner benkemt --limit 14", Fixture("item-list.json"));

        var items = await Host.ItemsAsync(Project);

        Assert.Equal(4, items.Count);
        Assert.Equal(["1000", "14"], _gh.Calls.Select(c => c.Arguments[6]));
    }

    [Fact]
    public async Task Sub_issues_and_issue_view()
    {
        _gh.Answer("api", Fixture("sub-issues.json"));
        _gh.Answer("issue view", Fixture("issue-view.json"));

        var subIssues = await Host.SubIssuesAsync("benkemt/spec-demo", 1);
        var issue = await Host.IssueAsync("cli/cli", 15187);

        Assert.Equal([2, 3, 4], subIssues.Select(i => i.Number));
        Assert.Equal(["CLOSED", "CLOSED", "OPEN"], subIssues.Select(i => i.State));
        Assert.Equal("https://github.com/benkemt/spec-demo/issues/2", subIssues[0].Url);
        Assert.Equal("Demo ticket 1", subIssues[0].Title);
        Assert.StartsWith("```yaml\nid: T1\n", subIssues[0].Body);

        Assert.Equal(15187, issue.Number);
        Assert.Equal("https://github.com/cli/cli/issues/15187", issue.Url);
        Assert.Contains(issue.State, new[] { "OPEN", "CLOSED" });
        Assert.StartsWith("### Describe the bug", issue.Body);
    }

    [Fact]
    public async Task Pr_list_gives_the_open_pr_of_the_branch_or_none()
    {
        _gh.Answer("pr list", Fixture("pr-list.json"));
        Assert.Equal(new PullRequestRef(15192, "https://github.com/cli/cli/pull/15192"), await Host.FindOpenPullRequestAsync(Repo, Branch));

        _gh.Answer("pr list", Fixture("pr-list-empty.json"));
        Assert.Null(await Host.FindOpenPullRequestAsync(Repo, Branch));
    }

    [Theory]
    [InlineData("pr-view-open.json", "Open", null)]
    [InlineData("pr-view-merged.json", "Merged", "9171e63e7e6028db976bd064d9f65ce62c93d2ff")]
    [InlineData("pr-view-closed.json", "Closed", null)]
    public async Task Pr_view_gives_the_state_and_the_merge_commit(string fixture, string state, string? mergeCommit)
    {
        _gh.Answer("pr view", Fixture(fixture));

        Assert.Equal(new PullRequestStatus(Enum.Parse<PullRequestState>(state), mergeCommit), await Host.PullRequestStatusAsync("cli/cli", 15223));
    }

    [Fact]
    public async Task Pr_create_with_a_warning_line_before_the_url_gives_the_url_and_number()
    {
        _gh.Answer("pr create", "Warning: 1 uncommitted change\nhttps://github.com/benkemt/demo-app/pull/42\n");

        var pr = await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, "T1 - First job (#1)", "body");

        Assert.Equal(new PullRequestRef(42, "https://github.com/benkemt/demo-app/pull/42"), pr);
    }

    [Fact]
    public async Task A_scope_error_gives_the_refresh_hint()
    {
        _gh.Fail("project item-list", Fixture("scope-error.txt"));

        var error = await Assert.ThrowsAsync<CliFailureException>(() => Host.ItemsAsync(Project));

        Assert.Contains("missing required scopes", error.Failure.Message);
        Assert.Contains("gh auth refresh -s project`", error.Failure.Message);
        Assert.Single(_gh.Calls); // not a transient failure: not retried
    }

    [Fact]
    public async Task A_failure_is_typed_and_a_transient_one_is_retried()
    {
        _gh.Answer("pr view", Fixture("pr-view-open.json"));
        _gh.Fail("pr view", Fixture("../cli-errors/gh-s502.txt"), times: 1); // first: a 502
        Assert.Equal(PullRequestState.Open, (await Host.PullRequestStatusAsync(Repo, 7)).State);
        Assert.Equal(2, _gh.Calls.Count);

        _gh.Fail("pr close", Fixture("../cli-errors/gh-s404.txt"));
        var error = await Assert.ThrowsAsync<CliFailureException>(() => Host.ClosePullRequestAsync(Repo, 7));
        Assert.Equal(CliFailureKind.NotFound, error.Failure.Kind);
        Assert.DoesNotContain("gh auth refresh", error.Failure.Message);
    }

    [Theory]
    [InlineData("../x")]
    [InlineData("owner/..")]
    [InlineData("-R/x")]
    [InlineData("owner")]
    [InlineData("owner/repo/issues")]
    public async Task A_repository_that_is_not_owner_repo_is_refused_before_gh_runs(string repository)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Host.SubIssuesAsync(repository, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Host.ClosePullRequestAsync(repository, 1));
        Assert.Empty(_gh.Calls);
    }

    [Fact]
    public async Task A_branch_starting_with_a_dash_is_refused_before_gh_runs()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Host.FindOpenPullRequestAsync(Repo, "--web"));
        await Assert.ThrowsAsync<ArgumentException>(() => Host.CreateDraftPullRequestAsync(Repo, "-x", Branch, "t", "b"));
        Assert.Empty(_gh.Calls);
    }

    [Theory]
    [InlineData("benkemt/2", "benkemt", 2)]
    [InlineData(" my-org/12 ", "my-org", 12)]
    public void Project_of_the_configuration(string value, string owner, int number)
    {
        Assert.Equal(new GitHubProject(owner, number), GitHubProject.Parse(value));
    }

    [Theory]
    [InlineData("benkemt")]
    [InlineData("-x/2")]
    [InlineData("benkemt/0")]
    [InlineData("benkemt/two")]
    public void A_project_that_is_not_owner_number_is_refused(string value)
    {
        Assert.Throws<ArgumentException>(() => GitHubProject.Parse(value));
    }

    // Answers by the start of the argv; the last matching rule wins, a rule with `times` is used up.
    // Captures the body file while it exists, since the host removes it after the call.
    private sealed class FakeGh : IProcessRunner
    {
        private readonly List<(string Prefix, ProcessResult Result, int? Times)> _rules = [];

        public List<ProcessRequest> Calls { get; } = [];

        public List<(string Path, string Content)> BodyFiles { get; } = [];

        public void Answer(string prefix, string stdout) => _rules.Add((prefix, new ProcessResult(0, stdout, ""), null));

        public void Fail(string prefix, string stderr, int? times = null) => _rules.Add((prefix, new ProcessResult(1, "", stderr), times));

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var arguments = request.Arguments.ToArray();
            var bodyFile = Array.IndexOf(arguments, "--body-file");
            if (bodyFile >= 0)
            {
                BodyFiles.Add((arguments[bodyFile + 1], File.ReadAllText(arguments[bodyFile + 1])));
                arguments[bodyFile + 1] = "<file>";
            }
            Calls.Add(request with { Arguments = arguments });

            var line = string.Join(' ', request.Arguments);
            for (var i = _rules.Count - 1; i >= 0; i--)
            {
                var rule = _rules[i];
                if (!line.StartsWith(rule.Prefix, StringComparison.Ordinal))
                    continue;
                if (rule.Times is { } times)
                    _rules[i] = times > 1 ? rule with { Times = times - 1 } : rule with { Prefix = "\0used" };
                return Task.FromResult(rule.Result);
            }
            return Task.FromResult(new ProcessResult(0, "", ""));
        }
    }
}
