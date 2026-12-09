using System.Text;
using System.Text.Json.Nodes;
using Jidota.Spec;
using Jidota.WorkItems;

namespace Jidota.Tests.WorkItems;

// Ticket 40. `jidota workitems target | check` against the outputs of workitems.py, recorded in Fixtures/parity/workitems/
// (its README): the same exit code, the same JSON on stdout, the same git and az calls, argv for argv, and the same
// target.json and proposal.md. Where the script stopped on a Python error (traceback, exit 1), jidota prints
// {"error": <that error's message>} and exits 1.
[Trait("Category", "Unit")]
public sealed class WorkItemsParityTests
{
    private static JsonObject Case(string kind, string name) => kind == "target"
        ? WorkItemsHarness.Cases["target"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!.AsObject()
        : WorkItemsHarness.Cases["check"]!["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!.AsObject();

    public static TheoryData<string> TargetCases() => [.. WorkItemsHarness.Cases["target"]!.AsArray().Select(c => c!["name"]!.GetValue<string>())];

    public static TheoryData<string> CheckCases() =>
        [.. WorkItemsHarness.Cases["check"]!["cases"]!.AsArray().Select(c => c!["name"]!.GetValue<string>())];

    private static void SameOutput(WorkItemsHarness harness, JsonObject golden, int exit, string stdout)
    {
        Assert.Equal(golden["exit"]!.GetValue<int>(), exit);
        if (golden["crash"]?.GetValue<string>() is { } crash)
            Assert.Equal(PyJsonWriter.Dumps(new PyDict { ["error"] = new PyStr(crash) }) + "\n", harness.Normalize(stdout));
        else
            Assert.Equal(golden["stdout"]!.GetValue<string>(), harness.Normalize(stdout));
        Assert.Equal(golden["calls"]!.AsArray().Select(c => string.Join(' ', c!.AsArray().Select(a => a!.GetValue<string>()))),
            harness.Cli.Made.Select(a => string.Join(' ', a)));
    }

    [Theory]
    [MemberData(nameof(TargetCases))]
    public void Target_gives_the_json_calls_and_target_json_of_the_script(string name)
    {
        var testCase = Case("target", name);
        var document = testCase["document"]?.GetValue<string>();
        using var harness = new WorkItemsHarness(testCase, document is null ? null : new Dictionary<string, string> { [document] = "# Gap analysis\n" });
        var golden = WorkItemsHarness.Golden("target", name);

        var (exit, stdout) = harness.Run(["target", .. testCase["args"]!.AsArray().Select(a => a!.GetValue<string>())]);

        SameOutput(harness, golden, exit, stdout);
        var written = Directory.EnumerateFiles(harness.Work, "target.json", SearchOption.AllDirectories).ToList();
        var expected = golden["target"]?.GetValue<string>();
        Assert.Equal(expected is null ? 0 : 1, written.Count);
        if (expected is not null)
            Assert.Equal(expected, harness.Normalize(WorkItemsHarness.Text(written[0])!));
    }

    [Theory]
    [MemberData(nameof(CheckCases))]
    public void Check_gives_the_json_calls_and_proposal_of_the_script(string name)
    {
        var testCase = Case("check", name);
        var golden = WorkItemsHarness.Golden("check", name);
        using var harness = new WorkItemsHarness(testCase);
        var inGit = testCase["inGit"]?.GetValue<bool>() ?? true;
        var folder = harness.Folder(inGit);
        Directory.CreateDirectory(folder);
        var targetName = testCase["target"]?.GetValue<string>() ?? WorkItemsHarness.Cases["check"]!["target"]!.GetValue<string>();
        var target = Path.Combine(folder, "target.json");
        if (testCase["noTarget"]?.GetValue<bool>() != true)
            File.WriteAllBytes(target, Encoding.UTF8.GetBytes(WorkItemsHarness.Golden("target", targetName)["target"]!.GetValue<string>()
                .Replace("<root>", harness.Root.Replace('\\', '/'))));
        var plan = Path.Combine(folder, "plan.json");
        if (testCase["noPlan"]?.GetValue<bool>() != true)
            File.Copy(Path.Combine(WorkItemsHarness.Parity, "golden", "check", name, "plan.json"), plan);
        if (testCase["checked"]?.GetValue<bool>() == true)
            File.WriteAllText(Path.Combine(folder, "checked.json"), "{}\n");

        var (exit, stdout) = harness.Run(["check", "AUDIT.md", .. (testCase["args"]?.AsArray() ?? []).Select(a => a!.GetValue<string>())]);

        SameOutput(harness, golden, exit, stdout);
        Assert.Equal(golden["proposal"]?.GetValue<string>(), WorkItemsHarness.Text(Path.Combine(folder, "proposal.md")));
        var checkedFile = Path.Combine(folder, "checked.json");
        Assert.Equal(golden["checked"]!.GetValue<bool>(), File.Exists(checkedFile));
        if (exit == 0)
        {
            // The fingerprint of the plan validated, and of the target it was validated against.
            var stamp = JsonNode.Parse(File.ReadAllText(checkedFile))!;
            Assert.Equal(WorkItemsScript.Fingerprint(plan, target), stamp["fingerprint"]!.GetValue<string>());
            Assert.Equal("2026-12-09T10:00:00Z", stamp["at"]!.GetValue<string>());
        }
    }

    [Fact]
    public void To_text_gives_the_text_of_the_script()
    {
        var rows = JsonNode.Parse(File.ReadAllText(Path.Combine(WorkItemsHarness.Parity, "golden", "to-text.json")))!.AsArray();

        Assert.All(rows, row => Assert.Equal(row![1]!.GetValue<string>(), PlanText.ToText(row[0]!.GetValue<string>())));
    }

    [Fact]
    public void Json_is_read_and_written_as_python_reads_and_writes_it()
    {
        var rows = JsonNode.Parse(File.ReadAllText(Path.Combine(WorkItemsHarness.Parity, "golden", "json.json")))!.AsArray();

        Assert.All(rows, row =>
        {
            var text = row!["text"]!.GetValue<string>();
            if (row["error"]?.GetValue<string>() is { } error)
                Assert.Equal(error, Assert.Throws<PyJsonDecodeException>(() => PyJsonReader.Loads(text)).Message);
            else
            {
                var value = PyJsonReader.Loads(text);
                Assert.Equal(row["dumps"]!.GetValue<string>(), PyJsonWriter.Dumps(value));
                Assert.Equal(row["repr"]!.GetValue<string>(), Py.Repr(value));
            }
        });
    }
}
