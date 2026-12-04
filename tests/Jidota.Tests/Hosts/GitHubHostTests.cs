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

    private readonly FakeCli _gh = new();

    private GitHubHost Host => new(new CliRetry(_gh, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) }), Jidota.Recording.SecretSet.Empty);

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

    // Ticket 13: the Status options of jidota init.
    private const string FieldId = "PVTSSF_lAHOAXMC3M4BunGmzhsqw2s";

    [Fact]
    public async Task Single_select_options_are_read_with_their_color_and_description()
    {
        _gh.Answer("api graphql", Fixture("field-options.json"));

        var options = await Host.SingleSelectOptionsAsync("PVTSSF_lAHOAXMC3M4Bna5tzhl_oLw");

        Assert.Equal(
            [
                new SingleSelectOption("f75ad846", "Todo", "GREEN", "This item hasn't been started"),
                new SingleSelectOption("8f4d7914", "Ready", "GREEN", ""),
                new SingleSelectOption("47fc9ee4", "In Progress", "YELLOW", "This is actively being worked on"),
                new SingleSelectOption("98236657", "Done", "PURPLE", "This has been completed"),
            ],
            options);
        Assert.Equal(
            ["api", "graphql", "-f", "query=" + GitHubHost.OptionsQuery, "-f", "fieldId=PVTSSF_lAHOAXMC3M4Bna5tzhl_oLw"],
            _gh.Calls.Single().Arguments);
    }

    // The four options of the temporary Project as they were before jidota init added the two others.
    private static List<SingleSelectOption> FourOfTheRecordedProject()
    {
        var six = System.Text.Json.JsonDocument.Parse(Fixture("field-options-six.json")).RootElement
            .GetProperty("data").GetProperty("node").GetProperty("options").EnumerateArray()
            .Select(o => new SingleSelectOption(o.GetProperty("id").GetString(), o.GetProperty("name").GetString()!,
                o.GetProperty("color").GetString()!, o.GetProperty("description").GetString()!))
            .ToList();
        return [.. six.Where(o => o.Name is not ("In Review" or "Needs human"))];
    }

    [Fact]
    public async Task Update_sends_the_whole_list_through_a_file_existing_options_with_their_ids()
    {
        _gh.Answer("api graphql --input", Fixture("update-field-options.json"));
        var four = FourOfTheRecordedProject();
        var options = Jidota.Cli.Init.StatusOptions.WithJidotaOptions(four)!;

        await Host.UpdateSingleSelectOptionsAsync(FieldId, options);

        Assert.Equal(["api", "graphql", "--input", "<file>"], _gh.Calls.Single().Arguments);
        var (path, content) = Assert.Single(_gh.BodyFiles);
        Assert.False(File.Exists(path));
        var request = System.Text.Json.JsonDocument.Parse(content).RootElement;
        Assert.Equal(GitHubHost.UpdateOptionsMutation, request.GetProperty("query").GetString());
        var variables = request.GetProperty("variables");
        Assert.Equal(FieldId, variables.GetProperty("fieldId").GetString());
        var sent = variables.GetProperty("options").EnumerateArray().ToList();
        Assert.Equal(["Todo", "Ready", "In Progress", "In Review", "Needs human", "Done"], sent.Select(o => o.GetProperty("name").GetString()));
        foreach (var option in four)
        {
            var match = sent.Single(o => o.GetProperty("name").GetString() == option.Name);
            Assert.Equal(option.Id, match.GetProperty("id").GetString());
            Assert.Equal(option.Color, match.GetProperty("color").GetString());
            Assert.Equal(option.Description, match.GetProperty("description").GetString());
        }
        // A new option has no id at all, not a null one.
        Assert.All(sent.Where(o => o.GetProperty("name").GetString() is "In Review" or "Needs human"),
            o => Assert.False(o.TryGetProperty("id", out _)));
    }

    [Fact]
    public async Task An_update_that_gives_an_existing_option_a_new_id_fails()
    {
        // As if the mutation had replaced Ready (c2034cff): items set to it would have lost their value.
        _gh.Answer("api graphql --input", Fixture("update-field-options.json").Replace("c2034cff", "0badc0de"));

        var error = await Assert.ThrowsAsync<CliFailureException>(() =>
            Host.UpdateSingleSelectOptionsAsync(FieldId, Jidota.Cli.Init.StatusOptions.WithJidotaOptions(FourOfTheRecordedProject())!));

        Assert.Contains("Ready", error.Message);
        Assert.DoesNotContain("Todo", error.Message);
    }

    [Fact]
    public async Task A_scope_error_on_the_status_options_gives_the_refresh_hint()
    {
        _gh.Fail("api graphql", Fixture("scope-error.txt"));

        var error = await Assert.ThrowsAsync<CliFailureException>(() => Host.SingleSelectOptionsAsync(FieldId));

        Assert.Contains("gh auth refresh -s project`", error.Failure.Message);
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
}
