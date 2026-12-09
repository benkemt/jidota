using System.Text;
using System.Text.Json.Nodes;
using Jidota.WorkItems;

namespace Jidota.Tests.WorkItems;

// Ticket 40. What the parity set does not show on its own: the fingerprint, the work files kept out of the working tree,
// a Task quoting code that is not at its line, a parent chain that comes back on itself, and the argparse exit code.
[Trait("Category", "Unit")]
public sealed class WorkItemsTests : IDisposable
{
    private static readonly JsonObject CheckCase = new() { ["name"] = "unit", ["origin"] = "https://dev.azure.com/demo-org/Demo%20Project/_git/demo-app" };

    private readonly WorkItemsHarness _harness = new(CheckCase);

    public void Dispose() => _harness.Dispose();

    private string Folder => _harness.Folder();

    private static JsonObject BasePlan() => WorkItemsHarness.Cases["check"]!["plan"]!.DeepClone().AsObject();

    private static JsonObject Item(JsonObject plan, string key) =>
        plan["items"]!.AsArray().Single(i => i!["key"]!.GetValue<string>() == key)!.AsObject();

    // target.json of the agile case and the plan, in the work folder of AUDIT.md.
    private void Prepare(JsonObject plan)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(Path.Combine(Folder, "target.json"),
            WorkItemsHarness.Golden("target", "agile-origin")["target"]!.GetValue<string>().Replace("<root>", _harness.Root.Replace('\\', '/')));
        File.WriteAllText(Path.Combine(Folder, "plan.json"), plan.ToJsonString(), new UTF8Encoding(false));
    }

    private string Fingerprint() => JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "checked.json")))!["fingerprint"]!.GetValue<string>();

    [Fact]
    public void The_fingerprint_changes_when_plan_json_changes_by_one_character()
    {
        Prepare(BasePlan());
        Assert.Equal(0, _harness.Run("check", "AUDIT.md").Exit);
        var first = Fingerprint();

        // "Diagnosable message sender" -> "Diagnosable message senders": one character more, still a clean plan.
        var plan = BasePlan();
        Item(plan, "sender")["title"] = "Diagnosable message senders";
        Prepare(plan);
        Assert.Equal(0, _harness.Run("check", "AUDIT.md").Exit);

        Assert.NotEqual(first, Fingerprint());
        Assert.Equal(WorkItemsScript.Fingerprint(Path.Combine(Folder, "plan.json"), Path.Combine(Folder, "target.json")), Fingerprint());
    }

    [Fact]
    public void The_fingerprint_is_sha256_of_plan_then_target()
    {
        Directory.CreateDirectory(Folder);
        var (plan, target) = (Path.Combine(Folder, "plan.json"), Path.Combine(Folder, "target.json"));
        File.WriteAllText(plan, "{}");
        File.WriteAllText(target, "[]");

        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("{}[]"u8)), WorkItemsScript.Fingerprint(plan, target));
        File.WriteAllText(plan, "{ }");
        Assert.NotEqual(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData("{}[]"u8)), WorkItemsScript.Fingerprint(plan, target));
    }

    [Fact]
    public void A_task_quoting_code_not_at_its_line_breaks_a_rule()
    {
        var plan = BasePlan();
        // Line 22 of src/ThreadTimer.cpp is "    ::SetEvent(m_hAskEnd);": the CreateEvent line is 16 lines above, out of reach.
        Item(plan, "timer-exit-createevent")["description"] = Item(plan, "timer-exit-createevent")["description"]!.GetValue<string>()
            .Replace("src/ThreadTimer.cpp:6", "src/ThreadTimer.cpp:22");
        Prepare(plan);
        File.WriteAllText(Path.Combine(Folder, "checked.json"), "{}");

        var (exit, stdout) = _harness.Run("check", "AUDIT.md");

        Assert.Equal(3, exit);
        var output = JsonNode.Parse(stdout)!;
        Assert.Equal("1 rule(s) broken in plan.json", output["error"]!.GetValue<string>());
        Assert.Equal(["timer-exit-createevent: quoted line not found at src/ThreadTimer.cpp:22-22: m_hAskEnd = ::CreateEvent(NULL, TRUE, FALSE, NULL);"],
            output["errors"]!.AsArray().Select(e => e!.GetValue<string>()));
        // A plan that breaks a rule leaves no fingerprint that create would accept, and no proposal.
        Assert.False(File.Exists(Path.Combine(Folder, "checked.json")));
        Assert.False(File.Exists(Path.Combine(Folder, "proposal.md")));
    }

    [Fact]
    public void Target_writes_target_json_in_the_git_directory_only()
    {
        var testCase = WorkItemsHarness.Cases["target"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == "agile-origin")!.AsObject();
        using var harness = new WorkItemsHarness(testCase);
        var files = Directory.EnumerateFiles(harness.Work, "*", SearchOption.AllDirectories).ToHashSet();

        Assert.Equal(0, harness.Run("target", "AUDIT.md").Exit);

        var added = Directory.EnumerateFiles(harness.Work, "*", SearchOption.AllDirectories).Where(f => !files.Contains(f))
            .Select(f => Path.GetRelativePath(harness.Work, f).Replace('\\', '/')).ToList();
        Assert.Equal([".git/workitems/audit/target.json"], added);
    }

    [Fact]
    public void Check_writes_proposal_and_checked_json_in_the_git_directory_only()
    {
        Prepare(BasePlan());
        var files = Directory.EnumerateFiles(_harness.Work, "*", SearchOption.AllDirectories).ToHashSet();

        Assert.Equal(0, _harness.Run("check", "AUDIT.md").Exit);

        var added = Directory.EnumerateFiles(_harness.Work, "*", SearchOption.AllDirectories).Where(f => !files.Contains(f))
            .Select(f => Path.GetRelativePath(_harness.Work, f).Replace('\\', '/')).Order().ToList();
        Assert.Equal([".git/workitems/audit/checked.json", ".git/workitems/audit/proposal.md"], added);
    }

    [Fact]
    public void A_parent_chain_that_comes_back_on_itself_is_reported_not_followed_for_ever()
    {
        // The epic hangs under its own feature: workitems.py loops for ever in lineage() on the dependency config-period
        // has; jidota reports the broken parent rule and stops.
        var plan = BasePlan();
        Item(plan, "observability")["parent"] = "timer";
        Prepare(plan);

        var run = Task.Run(() => _harness.Run("check", "AUDIT.md"));

        Assert.True(run.Wait(TimeSpan.FromSeconds(30)), "check did not finish");
        Assert.Equal(3, run.Result.Exit);
        Assert.Contains("observability: an epic's parent is null or an existing work item id",
            JsonNode.Parse(run.Result.Stdout)!["errors"]!.AsArray().Select(e => e!.GetValue<string>()));
    }

    [Theory]
    [InlineData]
    [InlineData("target")]
    [InlineData("check")]
    [InlineData("check", "AUDIT.md", "--sample")]
    [InlineData("target", "AUDIT.md", "--bogus")]
    [InlineData("target", "AUDIT.md", "--org")]
    public void A_bad_argument_list_exits_2_as_argparse_does(params string[] args)
    {
        var (exit, stdout) = _harness.Run(args);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Empty(_harness.Cli.Made);
    }
}
