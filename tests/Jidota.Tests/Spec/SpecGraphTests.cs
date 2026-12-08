using System.CommandLine;
using System.Text.Json;
using Jidota.Cli;
using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.Tests.Spec;

// Ticket 37. `jidota spec graph` against the outputs of ticket_graph.py recorded in Fixtures/parity/graph/ (its README), on
// Graph/tickets (T1–T5, linked into the fixtures by the test project) and on the folders of invalid/. Python is not run.
[Trait("Category", "Unit")]
public sealed class SpecGraphTests
{
    private static readonly string Parity = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity", "graph");

    private static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "cases.json"))).RootElement;

    public static TheoryData<string> CaseNames() => [.. Cases.EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Same_arguments_give_the_output_and_exit_code_of_the_script(string name)
    {
        var testCase = Cases.EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
        var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "golden", $"{name}.json"))).RootElement;

        var (exit, stdout, stderr) = Graph([.. testCase.GetProperty("args").EnumerateArray().Select(a => a.GetString()!)]);

        Assert.Equal(golden.GetProperty("exit").GetInt32(), exit);
        Assert.Equal(golden.GetProperty("stdout").GetString(), stdout);
        var expected = golden.GetProperty("stderr");
        if (expected.ValueKind == JsonValueKind.Array)
            // A cycle: Python's path depends on PYTHONHASHSEED; jidota's is always one of those it gives.
            Assert.Contains(stderr, expected.EnumerateArray().Select(e => e.GetString()));
        else if (expected.GetString()!.StartsWith("usage: ", StringComparison.Ordinal))
            // An argparse error: same exit code and nothing on stdout; the usage text is System.CommandLine's.
            Assert.NotEqual("", stderr);
        else
            Assert.Equal(expected.GetString(), stderr);
    }

    [Fact]
    public void The_sample_tickets_give_the_waves_and_frontier_of_the_graph_readme()
    {
        var (exit, stdout, _) = Graph(["tickets"]);

        Assert.Equal(0, exit);
        Assert.Equal(
            "Vagues (ordre topologique) :\n  1. T1, T3\n  2. T2 [HUMAN], T4\n  3. T5\n\n" +
            "Frontière (fusionnés : aucun) :\n  -> sous-agents : ['T1', 'T3']\n  -> humain      : -\n", stdout);
    }

    [Fact]
    public void A_cycle_exits_2_with_the_python_message()
    {
        var (exit, stdout, stderr) = Graph(["invalid/cycle"]);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Equal("Graphe invalide :\n  - cycle détecté : T1 -> T2 -> T3 -> T1\n", stderr);
    }

    [Fact]
    public void An_unknown_depends_on_exits_2_with_the_python_message()
    {
        var (exit, stdout, stderr) = Graph(["invalid/unknown", "--json"]);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Equal("Graphe invalide :\n  - T2: dépend de 'ABB-99', inconnu dans ce lot\n", stderr);
    }

    [Fact]
    public void In_progress_removes_those_ids_from_the_frontier()
    {
        var (_, before, _) = Graph(["tickets", "--merged", "T1", "--json"]);
        var (exit, after, _) = Graph(["tickets", "--merged", "T1", "--in-progress", "T3,T2", "--json"]);

        Assert.Equal(0, exit);
        Assert.Equal(["T3", "T4"], Frontier(before).Agents);
        Assert.Equal(["T2"], Frontier(before).Humans);
        Assert.Equal(["T4"], Frontier(after).Agents);
        Assert.Empty(Frontier(after).Humans);
    }

    [Fact]
    public void Json_wins_over_mermaid_and_the_text_is_the_default()
    {
        Assert.Equal(Graph(["tickets", "--json"]).Stdout, Graph(["tickets", "--mermaid", "--json"]).Stdout);
        Assert.StartsWith("graph LR\n", Graph(["tickets", "--mermaid"]).Stdout);
        Assert.StartsWith("Vagues", Graph(["tickets"]).Stdout);
    }

    [Fact]
    public void Output_ends_its_lines_as_print_does()
    {
        var output = new StringWriter();
        var root = new RootCommand { SpecCommand.Create(Services) };

        JidotaCommand.Invoke(root, ["spec", "graph", "tickets", "--mermaid"], new InvocationConfiguration { Output = output, Error = new StringWriter() });

        // graph LR, 5 tickets, 5 edges, 2 classDef, 1 class: 14 lines, each ended.
        Assert.Equal(15, output.ToString().Split(Environment.NewLine).Length);
        Assert.EndsWith($"class T1,T3 ready{Environment.NewLine}", output.ToString());
    }

    // --- helpers ---------------------------------------------------------------------------------------------------------

    private static readonly SpecServices Services = new(() => throw new InvalidOperationException("spec graph starts no CLI"), TimeProvider.System, Parity);

    // Runs `jidota spec graph <args>` in the parity folder; line endings "\n" and a path separator "/", as recorded.
    private static (int Exit, string Stdout, string Stderr) Graph(string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var root = new RootCommand { SpecCommand.Create(Services) };
        var exit = JidotaCommand.Invoke(root, ["spec", "graph", .. args], new InvocationConfiguration { Output = output, Error = error });
        return (exit, Recorded(output.ToString()), Recorded(error.ToString()));
    }

    private static string Recorded(string text) =>
        text.Replace(Environment.NewLine, "\n").Replace(@"\\", "/").Replace('\\', '/');

    private static (string[] Agents, string[] Humans) Frontier(string json)
    {
        var frontier = JsonDocument.Parse(json).RootElement.GetProperty("frontier");
        return ([.. frontier.GetProperty("agents").EnumerateArray().Select(a => a.GetString()!)],
            [.. frontier.GetProperty("humans").EnumerateArray().Select(a => a.GetString()!)]);
    }
}
