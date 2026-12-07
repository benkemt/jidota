using System.Text.RegularExpressions;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Jobs;
using Jidota.Recording;
using Jidota.Spec;

namespace Jidota.Tests.Jobs;

// Ticket 24: the description of a job's draft PR, from the job files (Fixtures/pr-body/README.md).
[Trait("Category", "Unit")]
public sealed partial class PrDeliveryDescriptionTests
{
    private const string JobId = "007-t5-remove-server-header";
    private const string EscalateReason = "A public contract changed: the response headers of every endpoint (build.md, Round 1), see #12 of the spec.";

    // A bare #<n>: not preceded by a word character, "/", "&" or "#", and outside code spans.
    [GeneratedRegex(@"(?<![\w/&#`])#\d+\b(?!`)")]
    private static partial Regex BareKey();

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "pr-body", name)).ReplaceLineEndings("\n");

    private static Job Job(bool escalated) => new()
    {
        Id = JobId, TicketUrl = "https://github.com/owner/specs/issues/41", TicketId = "T5", Key = "#41",
        Title = "Remove the Server header", SpecUrl = "https://github.com/owner/specs/issues/40",
        SpecTitle = "Spec 30 — Remove the server headers", CodeRepository = "https://github.com/owner/web.git", StartBranch = "main",
        Branch = "factory/" + JobId, Worktree = "/data/jidota/worktrees/" + JobId, Stage = JobStage.Pr,
        Reason = escalated ? EscalateReason : null,
    };

    private static List<ReviewRound> Rounds(bool rework) => rework
        ?
        [
            new() { JobId = JobId, Number = 1, Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Changes }, new() { Reviewer = "code", Verdict = Verdict.Pass }] },
            new() { JobId = JobId, Number = 2, Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Pass }, new() { Reviewer = "code", Verdict = Verdict.Pass }] },
        ]
        : [new() { JobId = JobId, Number = 1, Verdicts = [new() { Reviewer = "security", Verdict = Verdict.Pass }, new() { Reviewer = "code", Verdict = Verdict.Pass }] }];

    private static readonly List<JobWorkItem> ScopeItems =
    [
        new() { JobId = JobId, Tracker = Tracker.AzureDevOps, ItemId = "1084", Title = "Hide the server version" },
        new() { JobId = JobId, Tracker = Tracker.GitHub, ItemId = "https://github.com/owner/specs/issues/7", Title = "Harden the headers" },
    ];

    private sealed class NoSecrets : ISecretMasker
    {
        public string Mask(string text) => text;
    }

    private sealed class OneSecret(string secret) : ISecretMasker
    {
        public string Mask(string text) => text.Replace(secret, "***");
    }

    // GitHub: a build and a rework round; Azure DevOps: the build only.
    private static PullRequestDescriptionInput Input(HostKind host, bool escalated, string? buildMd = null) => new(
        Job(escalated), host, escalated,
        buildMd ?? Fixture(host == HostKind.GitHub ? "build.md" : "build-no-round.md"),
        Fixture(escalated ? "decision.md" : "decision-approve.md"),
        Rounds(rework: host == HostKind.GitHub), ScopeItems);

    // The host by name: HostKind is internal to jidota, a theory parameter is public.
    public static TheoryData<string, bool, string> Goldens() => new()
    {
        { "github", false, "github.golden.md" },
        { "github", true, "github-escalated.golden.md" },
        { "ado", false, "ado.golden.md" },
        { "ado", true, "ado-escalated.golden.md" },
    };

    private static HostKind Host(string name) => name == "github" ? HostKind.GitHub : HostKind.AzureDevOps;

    [Theory]
    [MemberData(nameof(Goldens))]
    public void The_description_matches_its_golden_file(string hostName, bool escalated, string golden)
    {
        var host = Host(hostName);
        Assert.Equal(Fixture(golden), PullRequestDescription.Build(Input(host, escalated), new NoSecrets()));
    }

    [Theory]
    [MemberData(nameof(Goldens))]
    public void The_description_has_every_part(string hostName, bool escalated, string golden)
    {
        _ = golden;
        var host = Host(hostName);
        var body = PullRequestDescription.Build(Input(host, escalated), new NoSecrets());
        var lines = body.Split('\n');

        Assert.Equal(escalated, lines[0].StartsWith("> **Escalated: a human decides.** A public contract changed", StringComparison.Ordinal));
        Assert.Contains("- Ticket: T5 — https://github.com/owner/specs/issues/41", lines);
        Assert.Contains("- Spec: Spec 30 — Remove the server headers — https://github.com/owner/specs/issues/40", lines);
        Assert.Contains($"- Job: `{JobId}`, `factory/{JobId}` → `main`", lines);
        if (host == HostKind.GitHub)
        {
            // The last round's proof, and no separate test counts.
            Assert.Contains("## Proof — Round 1", lines);
            Assert.DoesNotContain("## Test counts", lines);
            Assert.Contains("| 2 | PASS | PASS |", lines);
            Assert.Contains("## Features", lines);
            Assert.Contains("- ADO 1084 — Hide the server version", lines);
            Assert.Contains("- https://github.com/owner/specs/issues/7 — Harden the headers", lines);
        }
        else
        {
            Assert.Contains("## Proof", lines);
            Assert.Contains("## Test counts", lines);
            // On Azure DevOps the work items are linked, not named.
            Assert.DoesNotContain("## Features", lines);
            Assert.DoesNotContain("1084", body);
        }
        Assert.Contains("| Round | security | code |", lines);
        Assert.Contains($"## Decision: {(escalated ? "ESCALATE" : "APPROVE")}", lines);
        Assert.DoesNotContain($"# Decision — {JobId}", lines);
        Assert.StartsWith("Draft opened by the JidoTa code factory.", lines[^2]);
        Assert.Contains($"`jobs/{JobId}/` in the jidota folder", lines[^2]);
        Assert.Contains("Marking it ready, approving and completing it stay human.", lines[^2]);
    }

    [Theory]
    [MemberData(nameof(Goldens))]
    public void No_line_of_the_description_holds_a_bare_key(string hostName, bool escalated, string golden)
    {
        _ = golden;
        var host = Host(hostName);
        var body = PullRequestDescription.Build(Input(host, escalated), new NoSecrets());

        Assert.All(body.Split('\n'), line => Assert.DoesNotMatch(BareKey(), line));
        // The copied ones are kept, in code: "#41" of a commit subject, "#12" of a reason.
        if (host == HostKind.GitHub)
            Assert.Contains("(`#41`)", body);
        if (escalated)
            Assert.Contains("see `#12` of the spec", body);
    }

    [Theory]
    [InlineData("see #41 and #7.", "see `#41` and `#7`.")]
    [InlineData("owner/repo#41 AB#12 &#123; ## Round 1", "owner/repo#41 AB#12 &#123; ## Round 1")]
    [InlineData("already `#41` in code", "already `#41` in code")]
    [InlineData("```\n#41 in a block\n```\n#41", "```\n#41 in a block\n```\n`#41`")]
    public void Only_bare_keys_outside_code_are_put_in_code(string text, string expected)
    {
        Assert.Equal(expected, PullRequestDescription.NoBareKeys(text));
    }

    [Fact]
    public void A_secret_in_build_md_is_masked_in_the_description()
    {
        const string secret = "ghp_s3cretTokenValue1234";
        var build = Fixture("build-no-round.md").Replace("`Passed: 3`", $"`Passed: 3` with token {secret}");

        var body = PullRequestDescription.Build(Input(HostKind.AzureDevOps, escalated: false, build), new OneSecret(secret));

        Assert.DoesNotContain(secret, body);
        Assert.Contains("with token ***", body);
    }

    [Fact]
    public void A_long_description_sent_to_Azure_DevOps_is_cut_to_4000_characters_with_the_pointer()
    {
        var rows = string.Concat(Enumerable.Range(1, 200).Select(i => $"| [new] AC-{i} line | Test{i} | `dotnet test` | pass |\n"));
        var build = Fixture("build-no-round.md").Replace("| [new] AC-1 No Server header", rows + "| [new] AC-1 No Server header");
        var body = PullRequestDescription.Build(Input(HostKind.AzureDevOps, escalated: false, build), new NoSecrets());
        Assert.True(body.Length > AzureDevOpsHost.DescriptionMax);

        // What the delivery hands to the Azure DevOps host, which writes it to the --description file.
        var description = AzureDevOpsHost.Description(body, "/data/jidota/jobs/" + JobId);

        Assert.True(description.Length <= 4000);
        Assert.EndsWith($"… truncated: see /data/jidota/jobs/{JobId}", description);
    }

    [Fact]
    public void An_Azure_DevOps_host_links_the_ADO_scope_work_item_ids_and_a_GitHub_host_none()
    {
        List<JobWorkItem> items =
        [
            .. ScopeItems,
            new() { JobId = JobId, Tracker = Tracker.AzureDevOps, ItemId = "1090", Title = "Second" },
        ];

        Assert.Equal([1084, 1090], PullRequestDelivery.WorkItemsToLink(HostKind.AzureDevOps, items));
        Assert.Empty(PullRequestDelivery.WorkItemsToLink(HostKind.GitHub, items));
    }
}
