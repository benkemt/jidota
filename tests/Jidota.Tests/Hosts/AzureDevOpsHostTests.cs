using Jidota.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Hosts;

// Ticket 10. az is never started: a fake runner answers with the outputs recorded in Fixtures/az/.
[Trait("Category", "Unit")]
public sealed class AzureDevOpsHostTests
{
    private const string Branch = "factory/001-t1-first-job";
    private const string Subject = "T1 - First job (#41)";
    private const string JobFolder = "/home/owner/.local/share/jidota/jobs/001-t1-first-job";
    private static readonly string[] Organization = ["--organization", "https://dev.azure.com/demo-org", "-o", "json"];

    // A project with a space, as ticket 06 gives it from an encoded remote.
    private static readonly RemoteRepository Repo = RemoteRepository.Parse("https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app")!;

    private readonly FakeCli _az = new();

    private AzureDevOpsHost Host => new(new CliRetry(_az, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) }), Jidota.Recording.SecretSet.Empty);

    private static string Fixture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "az", name));

    [Fact]
    public async Task Each_operation_sends_the_argv_of_the_table()
    {
        _az.Answer("repos pr list", Fixture("pr-list.json"));
        _az.Answer("repos pr create", Fixture("pr-create.json"));
        _az.Answer("repos pr show", Fixture("pr-show-active.json"));

        await Host.FindOpenPullRequestAsync(Repo, Branch);
        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, Subject, "the body", JobFolder);
        await Host.UpdatePullRequestAsync(Repo, 41, Subject, "the body", JobFolder);
        await Host.PullRequestStatusAsync(Repo, 41);
        await Host.ClosePullRequestAsync(Repo, 41);
        await Host.LinkWorkItemsAsync(Repo, 41, [1084, 1085]);

        string[][] expected =
        [
            ["repos", "pr", "list", "--project", "Demo Project", "--repository", "demo-app", "--source-branch", Branch, "--status", "active"],
            ["repos", "pr", "create", "--draft", "true", "--project", "Demo Project", "--repository", "demo-app", "--source-branch", Branch,
             "--target-branch", "main", "--title", Subject, "--description", "@<file>"],
            ["repos", "pr", "update", "--id", "41", "--title", Subject, "--description", "@<file>"],
            ["repos", "pr", "show", "--id", "41"],
            ["repos", "pr", "update", "--id", "41", "--status", "abandoned"],
            ["repos", "pr", "work-item", "add", "--id", "41", "--work-items", "1084", "1085"],
        ];
        Assert.All(_az.Calls, call => Assert.Equal("az", call.FileName));
        Assert.Equal(expected.Select(a => string.Join(" | ", a.Concat(Organization))), _az.Calls.Select(c => string.Join(" | ", c.Arguments)));
    }

    [Fact]
    public async Task Create_gives_the_pull_request_id_and_its_url()
    {
        _az.Answer("repos pr create", Fixture("pr-create.json"));

        var pr = await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, Subject, "body", JobFolder);

        Assert.Equal(new PullRequestRef(41, "https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app/pullrequest/41"), pr);
    }

    [Fact]
    public async Task List_gives_the_active_pull_request_of_the_branch_or_none()
    {
        _az.Answer("repos pr list", Fixture("pr-list.json"));
        Assert.Equal(41, (await Host.FindOpenPullRequestAsync(Repo, Branch))!.Number);

        _az.Answer("repos pr list", Fixture("pr-list-empty.json"));
        Assert.Null(await Host.FindOpenPullRequestAsync(Repo, Branch));
    }

    [Theory]
    [InlineData("pr-show-active.json", "Open", null)]
    [InlineData("pr-show-completed.json", "Merged", "c3a9e1f7b5d2c8e4a6f0b2d4e6a8c0e2f4a6b8d0")]
    [InlineData("pr-show-abandoned.json", "Closed", null)]
    public async Task Show_maps_the_status_and_gives_the_merge_commit(string fixture, string state, string? mergeCommit)
    {
        _az.Answer("repos pr show", Fixture(fixture));

        Assert.Equal(new PullRequestStatus(Enum.Parse<PullRequestState>(state), mergeCommit), await Host.PullRequestStatusAsync(Repo, 41));
    }

    [Theory]
    [InlineData("notSet")]
    [InlineData("all")]
    [InlineData("")]
    public async Task Any_other_status_is_closed(string status)
    {
        _az.Answer("repos pr show", Fixture("pr-show-active.json").Replace("\"status\": \"active\"", $"\"status\": \"{status}\""));

        Assert.Equal(PullRequestState.Closed, (await Host.PullRequestStatusAsync(Repo, 41)).State);
    }

    [Fact]
    public async Task A_4500_character_body_becomes_4000_characters_at_most_ending_with_the_pointer()
    {
        var body = new string('x', 4500);
        _az.Answer("repos pr create", Fixture("pr-create.json"));

        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, Subject, body, JobFolder);
        await Host.UpdatePullRequestAsync(Repo, 41, Subject, body, JobFolder);

        Assert.Equal(2, _az.BodyFiles.Count);
        Assert.All(_az.BodyFiles, file =>
        {
            Assert.True(file.Content.Length <= 4000, $"{file.Content.Length} characters");
            Assert.EndsWith($"… truncated: see {JobFolder}", file.Content);
            Assert.StartsWith(new string('x', 3920), file.Content);
            Assert.False(File.Exists(file.Path));
        });
    }

    [Theory]
    [InlineData(4000, 0)]
    [InlineData(4001, 200)]
    [InlineData(10_000, 3000)]
    public void A_description_never_exceeds_4000_characters(int bodyLength, int folderLength)
    {
        var folder = "/jobs/" + new string('f', folderLength);

        var description = AzureDevOpsHost.Description(new string('x', bodyLength), folder);

        Assert.True(description.Length <= 4000);
        if (bodyLength <= 4000)
            Assert.Equal(bodyLength, description.Length);
        else
            Assert.EndsWith($"… truncated: see {folder}", description);
    }

    [Fact]
    public void A_cut_never_splits_a_character()
    {
        var body = new string('x', 3919) + "😀" + new string('y', 600);

        var description = AzureDevOpsHost.Description(body, "/jobs/j");

        Assert.False(char.IsHighSurrogate(description[3918]) && !char.IsLowSurrogate(description[3919]));
        Assert.StartsWith(new string('x', 3919) + "\n\n", description);
    }

    [Fact]
    public async Task The_description_is_only_passed_through_a_file()
    {
        const string body = "## Proof\n\nA body with \"quotes\", @at and --flags.\n";
        _az.Answer("repos pr create", Fixture("pr-create.json"));

        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, Subject, body, JobFolder);
        await Host.UpdatePullRequestAsync(Repo, 41, Subject, body, JobFolder);

        Assert.All(_az.Calls, call => Assert.DoesNotContain(call.Arguments, a => a.Contains("Proof", StringComparison.Ordinal)));
        Assert.Equal([body, body], _az.BodyFiles.Select(f => f.Content));
    }

    [Fact]
    public async Task No_call_writes_to_a_work_item_other_than_the_pr_link()
    {
        _az.Answer("repos pr list", "[]");
        _az.Answer("repos pr create", Fixture("pr-create.json"));
        _az.Answer("repos pr show", Fixture("pr-show-active.json"));

        await Host.FindOpenPullRequestAsync(Repo, Branch);
        await Host.CreateDraftPullRequestAsync(Repo, "main", Branch, Subject, "b", JobFolder);
        await Host.UpdatePullRequestAsync(Repo, 41, Subject, "b", JobFolder);
        await Host.PullRequestStatusAsync(Repo, 41);
        await Host.ClosePullRequestAsync(Repo, 41);
        await Host.LinkWorkItemsAsync(Repo, 41, [1084]);
        await Host.LinkWorkItemsAsync(Repo, 41, []);

        // Every call is `az repos pr …`; the only one naming work items is `pr work-item add`, which
        // adds the link relation and nothing else (Fixtures/az/README.md). No `az boards`.
        Assert.All(_az.Calls, call => Assert.Equal(["repos", "pr"], call.Arguments.Take(2)));
        Assert.Equal(["work-item add"], _az.Calls.Where(c => c.Arguments.Any(a => a.Contains("work", StringComparison.Ordinal)))
            .Select(c => $"{c.Arguments[2]} {c.Arguments[3]}"));
        Assert.Equal(6, _az.Calls.Count); // no call for an empty list
    }

    [Theory]
    [InlineData("https://dev.azure.com/my%20org/My%20Project/_git/my%20repo", "https://dev.azure.com/my%20org/My%20Project/_git/my%20repo/pullrequest/7")]
    [InlineData("https://dev.azure.com/demo-org/R%26D%20Team/_git/app", "https://dev.azure.com/demo-org/R%26D%20Team/_git/app/pullrequest/7")]
    [InlineData("git@ssh.dev.azure.com:v3/demo-org/Demo%20Project/demo-app", "https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app/pullrequest/7")]
    [InlineData("https://demo-org.visualstudio.com/Demo%20Project/_git/demo-app", "https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app/pullrequest/7")]
    public void An_organization_or_project_with_a_space_gives_an_encoded_url(string remote, string url)
    {
        Assert.Equal(url, Host.PullRequestUrl(RemoteRepository.Parse(remote)!, 7));
    }

    [Fact]
    public async Task A_failure_is_typed_and_a_transient_one_is_retried()
    {
        _az.Answer("repos pr show", Fixture("pr-show-completed.json"));
        _az.Fail("repos pr show", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli-errors", "az-s502.txt")), times: 1);
        Assert.Equal(PullRequestState.Merged, (await Host.PullRequestStatusAsync(Repo, 42)).State);
        Assert.Equal(2, _az.Calls.Count);

        _az.Fail("repos pr update", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "cli-errors", "az-s404e.txt")));
        var error = await Assert.ThrowsAsync<CliFailureException>(() => Host.ClosePullRequestAsync(Repo, 42));
        Assert.Equal(CliFailureKind.NotFound, error.Failure.Kind);
    }

    [Fact]
    public async Task A_github_repository_or_a_value_az_would_misread_is_refused_before_az_runs()
    {
        var gitHub = RemoteRepository.Parse("https://github.com/benkemt/demo-app")!;

        await Assert.ThrowsAsync<ArgumentException>(() => Host.ClosePullRequestAsync(gitHub, 1));
        await Assert.ThrowsAsync<ArgumentException>(() => Host.FindOpenPullRequestAsync(Repo, "-x"));
        await Assert.ThrowsAsync<ArgumentException>(() => Host.FindOpenPullRequestAsync(Repo, "@secrets.txt"));
        await Assert.ThrowsAsync<ArgumentException>(() => Host.CreateDraftPullRequestAsync(Repo, "main", Branch, "@/etc/passwd", "b", JobFolder));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Host.LinkWorkItemsAsync(Repo, 41, [0]));
        Assert.Empty(_az.Calls);
    }
}
