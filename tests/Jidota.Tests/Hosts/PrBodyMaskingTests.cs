using Jidota.Hosts;
using Jidota.Recording;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Hosts;

// Ticket 14: every PR body is masked before it is written to the file gh or az reads.
[Trait("Category", "Unit")]
public sealed class PrBodyMaskingTests
{
    private const string Secret = "ghp_abcdefgh123";
    private const string Branch = "factory/001-t1-first-job";

    private readonly FakeCli _cli = new();
    private readonly SecretSet _secrets = SecretSet.Of([Secret]);

    private CliRetry Retry => new(_cli, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) });

    [Fact]
    public async Task A_github_pr_body_is_masked_at_creation_and_update()
    {
        _cli.Answer("pr create", "https://github.com/benkemt/demo-app/pull/7\n");
        var host = new GitHubHost(Retry, _secrets);

        await host.CreateDraftPullRequestAsync("benkemt/demo-app", "main", Branch, "T1 - First job (#1)", $"Ran with GITHUB_TOKEN={Secret}.");
        await host.UpdatePullRequestAsync("benkemt/demo-app", 7, "T1 - First job (#1)", $"Ran with GITHUB_TOKEN={Secret}.");

        Assert.Equal(["Ran with GITHUB_TOKEN=***.", "Ran with GITHUB_TOKEN=***."], _cli.BodyFiles.Select(f => f.Content));
    }

    [Fact]
    public async Task An_azure_devops_description_is_masked_before_it_is_cut()
    {
        _cli.Answer("repos pr create", File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "az", "pr-create.json")));
        var host = new AzureDevOpsHost(Retry, _secrets);
        var repository = RemoteRepository.Parse("https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app")!;
        // The secret straddles the cut: cut first, half of it would be published.
        var body = new string('x', AzureDevOpsHost.DescriptionCut - 5) + Secret + new string('y', 200);

        await host.CreateDraftPullRequestAsync(repository, "main", Branch, "T1 - First job (#41)", body, "/data/jidota/jobs/001-t1-first-job");
        await host.UpdatePullRequestAsync(repository, 41, "T1 - First job (#41)", body, "/data/jidota/jobs/001-t1-first-job");

        Assert.Equal(2, _cli.BodyFiles.Count);
        Assert.All(_cli.BodyFiles, f =>
        {
            Assert.DoesNotContain("ghp_", f.Content);
            Assert.Contains("***", f.Content);
            Assert.True(f.Content.Length <= AzureDevOpsHost.DescriptionMax);
        });
    }
}
