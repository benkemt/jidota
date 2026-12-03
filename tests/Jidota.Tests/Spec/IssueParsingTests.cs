using Jidota.Spec;

namespace Jidota.Tests.Spec;

// Ticket 05: a GitHub issue turned into a typed ticket or spec, or a validation reason.
[Trait("Category", "Unit")]
public class IssueParsingTests
{
    private static readonly string Fixtures = Path.Combine(AppContext.BaseDirectory, "Fixtures", "issues");

    // A Graph/tickets file as an issue: its "# " line is the issue title, the file is the body.
    private static (string Title, string Body) GraphTicket(string file)
    {
        var body = File.ReadAllText(Path.Combine(Fixtures, file));
        return (body.ReplaceLineEndings("\n").Split('\n')[0].TrimStart('#', ' '), body);
    }

    private static TicketIssue ParseTicket(string title, string body) =>
        Assert.IsType<ParsedIssue.Ticket>(IssueParser.ParseProjectItem(title, body)).Value;

    private static string Reason(ParsedIssue parsed) => Assert.IsType<ParsedIssue.Invalid>(parsed).Reason;

    [Fact]
    public void Every_field_of_a_Graph_ticket_is_read()
    {
        var (title, body) = GraphTicket("T3.md");

        var ticket = ParseTicket(title, body);

        Assert.Equal("T3", ticket.Id);
        Assert.Equal("ABB-35", ticket.Key);
        Assert.Empty(ticket.DependsOn);
        Assert.Equal("3f2e9f02", ticket.BaseCommit);
        Assert.Equal("dev", ticket.StartBranch);
        Assert.Equal(["installer/Roles/Verify.ps1", "installer/Common/Http.ps1"], ticket.Touches);
        Assert.Equal("Add the Headers checks to -Role Verify", ticket.Title);
        Assert.False(ticket.IsHuman);
    }

    [Theory]
    [InlineData("T1.md", "T1", new string[0])]
    [InlineData("T2.md", "T2", new[] { "ABB-33" })]
    [InlineData("T4.md", "T4", new[] { "ABB-33" })]
    [InlineData("T5.md", "T5", new[] { "ABB-34", "T3", "ABB-36" })]
    public void Depends_on_is_read_as_written(string file, string id, string[] dependsOn)
    {
        var (title, body) = GraphTicket(file);

        var ticket = ParseTicket(title, body);

        Assert.Equal(id, ticket.Id);
        Assert.Equal(dependsOn, ticket.DependsOn);
    }

    [Fact]
    public void Every_field_of_the_ticket_writer_frame_is_read_from_the_first_yaml_block_only()
    {
        var body = File.ReadAllText(Path.Combine(Fixtures, "published-ticket.md"));

        var ticket = ParseTicket("T5 — Update the installation guide", body);

        Assert.Equal("T5", ticket.Id);
        Assert.Equal("#33", ticket.Key);
        Assert.Equal("https://github.com/contoso/specs/issues/30", ticket.ParentSpec);
        Assert.Equal(["T1", "T3"], ticket.DependsOn); // not the T7 of the second block
        Assert.Equal("https://dev.azure.com/contoso/shop/_git/shop", ticket.CodeRepo);
        Assert.Equal("3f2e9f02", ticket.BaseCommit);
        Assert.Equal("dev", ticket.StartBranch);
        Assert.Equal(["installer/Steps/Web.ps1"], ticket.Touches); // touches written as a string
        Assert.Equal("Update the installation guide", ticket.Title);
    }

    [Theory]
    [InlineData("T2 — [HUMAN] Check the IIS headers", true, "[HUMAN] Check the IIS headers")]
    [InlineData("T12 – Fix the login", false, "Fix the login")]
    [InlineData("T3-Fix the login", false, "Fix the login")]
    [InlineData("Fix T3 — the login", false, "Fix T3 — the login")]
    public void The_title_loses_its_prefix_and_flags_human_tickets(string issueTitle, bool human, string title)
    {
        var ticket = ParseTicket(issueTitle, "```yaml\nid: T2\n```");

        Assert.Equal(human, ticket.IsHuman);
        Assert.Equal(title, ticket.Title);
    }

    [Fact]
    public void The_Graph_human_ticket_is_flagged()
    {
        var (title, body) = GraphTicket("T2.md");

        Assert.True(ParseTicket(title, body).IsHuman);
    }

    // Validation table, row 1: no yaml block, malformed yaml, or no id in a ticket.
    [Theory]
    [InlineData("No yaml here.")]
    [InlineData("```yaml\nid: [T1\n```")]
    [InlineData("```yaml\n- just a list\n```")]
    [InlineData("```yaml\ndepends_on: [T1]\ncode_repo: x\n```")]
    [InlineData("```yaml\nid: T1\ndepends_on: [[T2]]\n```")]
    [InlineData("```yaml\nid: ../../etc\n```")]
    [InlineData("```yaml\nid: T1\nstart_branch: [a, b]\n```")]
    public void Invalid_ticket_yaml(string body)
    {
        Assert.Equal("invalid ticket yaml", Reason(IssueParser.ParseProjectItem("T1 — Something", body)));
    }

    // Validation table, row 2.
    [Fact]
    public void Depends_on_naming_no_ticket_of_the_spec()
    {
        var ticket = ParseTicket("T4 — Fallback", "```yaml\nid: T4\ndepends_on: [T1, T9]\n```");

        var reason = IssueParser.CheckDependencies(ticket, ["T1", "T2", "T3", "T4"], "https://github.com/contoso/specs/issues/30");

        Assert.Equal("depends on 'T9', which is no ticket of spec https://github.com/contoso/specs/issues/30", reason);
    }

    // Validation table, row 3.
    [Fact]
    public void A_ticket_depending_on_itself()
    {
        var ticket = ParseTicket("T4 — Fallback", "```yaml\nid: T4\ndepends_on: [T4]\n```");

        Assert.Equal("depends on itself", IssueParser.CheckDependencies(ticket, ["T4"], "https://github.com/contoso/specs/issues/30"));
    }

    // Validation table, row 4, and the Project-item reading of the same body (§11, ticket 26).
    [Fact]
    public void A_body_with_neither_id_nor_child_specs()
    {
        const string body = "```yaml\ncode_repo: https://github.com/contoso/shop\n```";

        Assert.Equal("neither a ticket nor a spec", Reason(IssueParser.Parse("Something", body)));
        Assert.Equal("invalid ticket yaml", Reason(IssueParser.ParseProjectItem("Something", body)));
    }

    [Fact]
    public void Valid_dependencies_give_no_reason()
    {
        var ticket = ParseTicket("T5 — Docs", "```yaml\nid: T5\ndepends_on: [T1, T3]\n```");

        Assert.Null(IssueParser.CheckDependencies(ticket, ["T1", "T3", "T5"], "https://github.com/contoso/specs/issues/30"));
    }

    [Fact]
    public void Depends_on_T3_never_resolves_to_T30()
    {
        var ticket = ParseTicket("T5 — Docs", "```yaml\nid: T5\ndepends_on: [T3]\n```");

        var reason = IssueParser.CheckDependencies(ticket, ["T30", "T13", "T5"], "https://github.com/contoso/specs/issues/30");

        Assert.Equal("depends on 'T3', which is no ticket of spec https://github.com/contoso/specs/issues/30", reason);
    }

    [Fact]
    public void A_lone_depends_on_value_is_kept_as_one_dependency()
    {
        var ticket = ParseTicket("T5 — Docs", "```yaml\nid: T5\ndepends_on: T3\n```");

        Assert.Equal(["T3"], ticket.DependsOn);
    }

    [Fact]
    public void A_spec_gives_its_scope_items_with_tracker_id_and_title()
    {
        var body = File.ReadAllText(Path.Combine(Fixtures, "published-spec.md"));

        var spec = Assert.IsType<ParsedIssue.Spec>(IssueParser.Parse("Spec ADO #1084, ADO #1086 — Remove the server headers", body)).Value;

        Assert.Equal(
            [
                new SpecSource(SourceRole.Scope, Tracker.AzureDevOps, "1084", "Remove the Server header"),
                new SpecSource(SourceRole.Scope, Tracker.AzureDevOps, "1086", "Remove the X-Powered-By header"),
                new SpecSource(SourceRole.Scope, Tracker.GitHub, "https://github.com/contoso/specs/issues/12", "Headers on the API: also the dev site"),
            ],
            spec.ScopeItems);
        Assert.Equal(
            [
                new SpecSource(SourceRole.Context, Tracker.AzureDevOps, "1001", "Security audit 2026; listed the headers to remove"),
                new SpecSource(SourceRole.Context, Tracker.Other, "docs/install.md", "Installation guide"),
            ],
            spec.Sources.Where(s => s.Role == SourceRole.Context));
        Assert.Equal(["https://github.com/contoso/specs/issues/31", "https://github.com/contoso/specs/issues/32"], spec.ChildSpecs);
        Assert.Equal("https://dev.azure.com/contoso/shop/_git/shop", spec.CodeRepo);
        Assert.Equal("3f2e9f02", spec.BaseCommit);
    }

    [Fact]
    public void A_spec_item_of_the_Project_is_a_spec()
    {
        var body = File.ReadAllText(Path.Combine(Fixtures, "published-spec.md"));

        Assert.IsType<ParsedIssue.Spec>(IssueParser.ParseProjectItem("Spec — Remove the server headers", body));
    }

    [Fact]
    public void A_spec_with_an_empty_child_specs_is_a_spec()
    {
        var spec = Assert.IsType<ParsedIssue.Spec>(IssueParser.Parse("Spec", "```yaml\nsources:\n  - ADO #7 (scope): Title\nchild_specs: []\n```")).Value;

        Assert.Empty(spec.ChildSpecs);
        Assert.Equal("7", Assert.Single(spec.ScopeItems).Id);
    }
}
