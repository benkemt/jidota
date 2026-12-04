using Jidota.Cli.Init;
using Jidota.Hosts;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Cli;

// Ticket 13, "To verify" of ARCHITECTURE.md §11: on a real GitHub Project, adding In Review and Needs human
// keeps every existing option and the Status of every item. It changes the Project: run it only on a test
// Project, named by JIDOTA_TEST_PROJECT (owner/number), whose items have a Status and that lacks at least
// one of the two options. gh must be signed in with the project scope. Skipped otherwise.
[Trait("Category", "Integration")]
public sealed class StatusOptionsGitHubTests
{
    [SkippableFact]
    public async Task Adding_the_options_on_a_test_project_keeps_every_option_and_item_value()
    {
        var name = Environment.GetEnvironmentVariable("JIDOTA_TEST_PROJECT");
        Skip.If(string.IsNullOrEmpty(name), "JIDOTA_TEST_PROJECT is not set");
        var project = GitHubProject.Parse(name!);
        var host = new GitHubHost(new CliRetry(new ProcessRunner(NullLogger<ProcessRunner>.Instance), NullLogger<CliRetry>.Instance, new CliRetryOptions()), Jidota.Recording.SecretSet.Empty);

        var field = await host.StatusFieldAsync(project);
        Assert.NotNull(field);
        var itemsBefore = await host.ItemsAsync(project);
        Assert.Contains(itemsBefore, i => i.Status is not null);
        var before = await host.SingleSelectOptionsAsync(field.FieldId);
        var options = StatusOptions.WithJidotaOptions(before);
        Assert.NotNull(options);

        await host.UpdateSingleSelectOptionsAsync(field.FieldId, options);

        var after = await host.SingleSelectOptionsAsync(field.FieldId);
        Assert.All(before, option => Assert.Contains(option, after));
        Assert.Contains(after, o => o.Name == StatusOptions.InReview);
        Assert.Contains(after, o => o.Name == StatusOptions.NeedsHuman);
        Assert.Equal(options.Select(o => o.Name), after.Select(o => o.Name));

        var itemsAfter = await host.ItemsAsync(project);
        Assert.Equal(itemsBefore.Select(i => (i.Id, i.Status)), itemsAfter.Select(i => (i.Id, i.Status)));

        // A second init finds both and sends nothing.
        Assert.Null(StatusOptions.WithJidotaOptions(after));
    }
}
