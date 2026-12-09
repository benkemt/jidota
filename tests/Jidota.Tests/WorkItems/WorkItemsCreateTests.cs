using System.Text;
using System.Text.Json.Nodes;
using Jidota.WorkItems;

namespace Jidota.Tests.WorkItems;

// Ticket 41. `jidota workitems create` against the outputs of workitems.py, recorded in Fixtures/parity/workitems/golden/create/
// (its README): step after step of each case, the same exit code, JSON on stdout, git and az calls argv for argv, created.json
// and links.json, and at the end the same value files. Then what the ticket asks to see on its own: parents first, a failure
// resumed without duplicate, a plan changed since check refused, values only through files and no tag, the batch size.
[Trait("Category", "Unit")]
public sealed class WorkItemsCreateTests
{
    private static readonly JsonObject Create = WorkItemsHarness.Cases["create"]!.AsObject();

    private static IEnumerable<string> Names => Create["cases"]!.AsArray().Select(c => c!["name"]!.GetValue<string>());

    public static TheoryData<string> CreateCases() => [.. Names];

    private static JsonObject Case(string name) => Create["cases"]!.AsArray().Single(c => c!["name"]!.GetValue<string>() == name)!.AsObject();

    private static JsonObject Golden(string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(WorkItemsHarness.Parity, "golden", "create", name, "result.json")))!.AsObject();

    /// <summary>One step played: a run of <c>jidota workitems</c> (<see cref="Exit"/> is null for a file touched or removed).</summary>
    private sealed record Step(int? Exit, string Stdout, List<string[]> Calls, string? Created, string? Links)
    {
        public IEnumerable<string[]> Az => Calls.Where(c => c[0] == "az");

        public IEnumerable<string[]> Creates => Az.Where(c => c[3] == "create");

        public IEnumerable<string[]> Relations(string type) => Az.Where(c => c[3] == "relation" && c[Array.IndexOf(c, "--relation-type") + 1] == type);
    }

    // The case in a fresh working copy, as record_create builds it: target.json of agile-origin, the case's plan.json, the
    // fake az of create; each step in turn. Paths under the temporary folder come back written "<root>".
    private static (List<Step> Steps, Dictionary<string, string>? Values) Play(string name)
    {
        var testCase = Case(name);
        using var harness = new WorkItemsHarness(testCase);
        var folder = harness.Folder(testCase["inGit"]?.GetValue<bool>() ?? true);
        Directory.CreateDirectory(folder);
        var targetName = WorkItemsHarness.Cases["check"]!["target"]!.GetValue<string>();
        File.WriteAllBytes(Path.Combine(folder, "target.json"), Encoding.UTF8.GetBytes(WorkItemsHarness.Golden("target", targetName)["target"]!
            .GetValue<string>().Replace("<root>", harness.Root.Replace('\\', '/'))));
        File.Copy(Path.Combine(WorkItemsHarness.Parity, "golden", "create", name, "plan.json"), Path.Combine(folder, "plan.json"));
        var fake = new WorkItemsHarness.CreateFake();
        harness.Cli.Fallback = fake.Answer;

        string? Read(string file) => WorkItemsHarness.Text(Path.Combine(folder, file)) is { } text ? harness.Normalize(text) : null;

        var steps = new List<Step>();
        foreach (var step in testCase["steps"]!.AsArray().Select(s => s!.AsObject()))
        {
            if (step["touch"]?.GetValue<string>() is { } touched)
            {
                using (var stream = new FileStream(Path.Combine(folder, touched), FileMode.Append))
                    stream.WriteByte((byte)'\n');
                steps.Add(new Step(null, "", [], null, null));
                continue;
            }
            if (step["delete"]?.GetValue<string>() is { } deleted)
            {
                File.Delete(Path.Combine(folder, deleted));
                steps.Add(new Step(null, "", [], null, null));
                continue;
            }
            fake.Step(step);
            var before = harness.Cli.Made.Count;
            var (exit, stdout) = harness.Run([.. step["args"]!.AsArray().Select(a => a!.GetValue<string>())]);
            var calls = harness.Cli.Made.Skip(before).Select(c => c.Select(harness.Normalize).ToArray()).ToList();
            steps.Add(new Step(exit, harness.Normalize(stdout), calls, Read("created.json"), Read("links.json")));
        }
        var values = Path.Combine(folder, "values");
        var files = Directory.Exists(values)
            ? Directory.EnumerateFiles(values).ToDictionary(Path.GetFileName, f => WorkItemsHarness.Text(f)!)
            : null;
        return (steps, files);
    }

    [Theory]
    [MemberData(nameof(CreateCases))]
    public void Create_gives_the_json_calls_and_files_of_the_script(string name)
    {
        var golden = Golden(name);
        var (steps, values) = Play(name);

        var expected = golden["steps"]!.AsArray();
        Assert.Equal(expected.Count, steps.Count);
        foreach (var (want, got) in expected.Zip(steps))
        {
            if (want!["exit"] is null)
                continue;
            Assert.Equal(want["exit"]!.GetValue<int>(), got.Exit);
            var stdout = want["crash"]?.GetValue<string>() is { } crash
                ? PyJsonWriter.Dumps(new PyDict { ["error"] = new PyStr(crash) }) + "\n"
                : want["stdout"]!.GetValue<string>();
            Assert.Equal(stdout, got.Stdout);
            Assert.Equal(want["calls"]!.AsArray().Select(c => string.Join(' ', c!.AsArray().Select(a => a!.GetValue<string>()))),
                got.Calls.Select(c => string.Join(' ', c)));
            Assert.Equal(want["created"]?.GetValue<string>(), got.Created);
            Assert.Equal(want["links"]?.GetValue<string>(), got.Links);
        }
        var wantValues = golden["values"]?.AsObject().ToDictionary(v => v.Key, v => v.Value!.GetValue<string>());
        Assert.Equal(wantValues?.OrderBy(v => v.Key, StringComparer.Ordinal), values?.OrderBy(v => v.Key, StringComparer.Ordinal));
    }

    private static string Value(string[] call, string option) => call[Array.IndexOf(call, option) + 1];

    [Fact]
    public void One_epic_two_features_three_stories_are_created_parents_first_then_linked()
    {
        var (steps, _) = Play("golden");
        var run = steps[2];

        Assert.Equal(0, run.Exit);
        Assert.Equal(["Epic", "Feature", "User Story", "Task", "Task", "Feature", "User Story", "Task", "User Story", "Task"],
            run.Creates.Select(c => Value(c, "--type")));
        // Each item's parent link right after it, to an item created before it or to the existing work item it names.
        var ids = new List<string> { "1180" };
        foreach (var call in run.Az)
        {
            if (call[3] == "create")
                ids.Add((2001 + ids.Count - 1).ToString(System.Globalization.CultureInfo.InvariantCulture));
            else
            {
                Assert.Equal("parent", Value(call, "--relation-type"));
                Assert.Equal(ids[^1], Value(call, "--id"));
                Assert.Contains(Value(call, "--target-id"), ids[..^1]);
            }
        }
        Assert.Equal(10, run.Relations("parent").Count() + 1);
        Assert.Empty(run.Relations("predecessor").Concat(run.Relations("successor")));
        // The dependency links come once every item exists, always set on a new item.
        Assert.Empty(steps[3].Creates);
        Assert.Equal([["2007", "predecessor", "2003"], ["2008", "successor", "1205"]],
            steps[3].Az.Select(c => new[] { Value(c, "--id"), Value(c, "--relation-type"), Value(c, "--target-id") }));
        Assert.Contains("\"complete\": true", steps[3].Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void A_failure_at_the_fourth_item_stops_there_and_the_next_call_resumes_without_duplicate()
    {
        var (steps, _) = Play("fail-4th");
        var (failed, resumed) = (steps[1], steps[2]);

        Assert.Equal(1, failed.Exit);
        Assert.StartsWith("{\n  \"error\": \"timer-exit-createevent (", failed.Stdout, StringComparison.Ordinal);
        Assert.Equal(4, failed.Creates.Count());
        Assert.Same(failed.Az.Last(), failed.Creates.Last());
        Assert.Equal(3, JsonNode.Parse(failed.Created!)!.AsObject().Count);

        Assert.Equal(0, resumed.Exit);
        Assert.Equal("@<root>/work/.git/workitems/audit/values/timer-exit-createevent.title.txt", Value(resumed.Creates.First(), "--title"));
        var titles = failed.Creates.SkipLast(1).Concat(resumed.Creates).Select(c => Value(c, "--title")).ToList();
        Assert.Equal(10, titles.Count);
        Assert.Equal(titles.Count, titles.Distinct().Count());
        Assert.Equal(10, JsonNode.Parse(resumed.Created!)!.AsObject().Count);
    }

    [Theory]
    [InlineData("stale")]
    [InlineData("stale-target")]
    [InlineData("unchecked")]
    public void A_plan_changed_since_its_last_clean_check_is_refused_with_no_az_call(string name)
    {
        var refused = Play(name).Steps[^1];

        // Exit 1 as the script's FactoryError (ticket 41, Decided): SKILL.md routes on it.
        Assert.Equal(1, refused.Exit);
        Assert.Contains("plan.json changed since its last clean check", refused.Stdout, StringComparison.Ordinal);
        Assert.Empty(refused.Az);
        Assert.Null(refused.Created);
    }

    [Fact]
    public void No_az_argument_holds_a_value_of_an_item_and_none_sets_a_tag()
    {
        var calls = Names.SelectMany(name => Play(name).Steps).SelectMany(s => s.Az).ToList();

        Assert.NotEmpty(calls);
        Assert.All(calls, call =>
        {
            Assert.DoesNotContain(call, a => a.Contains('<', StringComparison.Ordinal) && !a.Contains("<root>", StringComparison.Ordinal));
            Assert.DoesNotContain(call, a => a.Contains("tag", StringComparison.OrdinalIgnoreCase));
            if (call[3] != "create")
                return;
            Assert.StartsWith("@<root>/", Value(call, "--title"), StringComparison.Ordinal);
            Assert.StartsWith("@<root>/", Value(call, "--description"), StringComparison.Ordinal);
            var fields = Array.IndexOf(call, "--fields");
            Assert.True(fields > 0);
            Assert.All(call[(fields + 1)..^4], pair => Assert.Matches(@"^[\w.]+=@<root>/", pair));
        });
    }

    [Fact]
    public void Batch_2_creates_two_items_per_call()
    {
        var runs = Play("batch-2").Steps.Skip(1).ToList();

        Assert.All(runs, run => Assert.Equal(0, run.Exit));
        Assert.Equal([2, 2, 2, 2, 2, 0, 0], runs.Select(r => r.Creates.Count()));
        Assert.Equal([0, 0, 0, 0, 0, 2, 0], runs.Select(r => r.Relations("predecessor").Count() + r.Relations("successor").Count()));
        Assert.Contains("\"complete\": true", runs[^1].Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void A_dry_run_creates_nothing()
    {
        var dry = Play("golden").Steps[1];

        Assert.Equal(0, dry.Exit);
        Assert.Empty(dry.Az);
        Assert.Null(dry.Created);
        Assert.Null(dry.Links);
        Assert.Contains("\"would_create\": 10", dry.Stdout, StringComparison.Ordinal);
    }

    [Fact]
    public void A_create_that_fails_on_a_transient_error_is_not_retried()
    {
        // A 5xx may come after Azure DevOps created the item: a second attempt would create it twice.
        var testCase = new JsonObject { ["name"] = "transient" };
        using var harness = new WorkItemsHarness(testCase);
        var folder = harness.Folder();
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "target.json"), WorkItemsHarness.Golden("target", "agile-origin")["target"]!.GetValue<string>()
            .Replace("<root>", harness.Root.Replace('\\', '/')));
        File.Copy(Path.Combine(WorkItemsHarness.Parity, "golden", "create", "golden", "plan.json"), Path.Combine(folder, "plan.json"));
        Assert.Equal(0, harness.Run("check", "AUDIT.md").Exit);
        harness.Cli.Fallback = argv => argv[3] == "create"
            ? new Jidota.Hosts.ProcessResult(1, "", "ERROR: Request failed: too many 500 error responses\n")
            : null;

        var (exit, stdout) = harness.Run("create", "AUDIT.md");

        Assert.Equal(1, exit);
        Assert.Single(harness.Cli.Made, c => c[0] == "az");
        Assert.Contains("az boards work-item create failed: ERROR: Request failed: too many 500 error responses", stdout, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("1.5")]
    [InlineData("_1")]
    [InlineData("")]
    public void A_batch_that_is_not_an_int_is_an_argparse_error(string batch)
    {
        using var harness = new WorkItemsHarness(new JsonObject { ["name"] = "args" });

        var (exit, stdout) = harness.Run("create", "AUDIT.md", "--batch", batch);

        Assert.Equal(2, exit);
        Assert.Empty(stdout);
        Assert.Empty(harness.Cli.Made);
    }

    [Fact]
    public void A_batch_is_read_as_python_reads_an_int()
    {
        // " +1_0 " is 10 for int(): the ten items of the plan in one call (a batch below 1 creates one item: batch-0).
        using var harness = new WorkItemsHarness(new JsonObject { ["name"] = "int" });
        var folder = harness.Folder();
        Directory.CreateDirectory(folder);
        File.WriteAllText(Path.Combine(folder, "target.json"), WorkItemsHarness.Golden("target", "agile-origin")["target"]!.GetValue<string>()
            .Replace("<root>", harness.Root.Replace('\\', '/')));
        File.Copy(Path.Combine(WorkItemsHarness.Parity, "golden", "create", "golden", "plan.json"), Path.Combine(folder, "plan.json"));
        Assert.Equal(0, harness.Run("check", "AUDIT.md").Exit);
        harness.Cli.Fallback = new WorkItemsHarness.CreateFake().Answer;

        Assert.Equal(0, harness.Run("create", "AUDIT.md", "--batch", " +1_0 ").Exit);
        Assert.Equal(10, harness.Cli.Made.Count(c => c[0] == "az" && c[3] == "create"));
    }
}
