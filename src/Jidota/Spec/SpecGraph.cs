using System.Text.Encodings.Web;
using System.Text.Json;

namespace Jidota.Spec;

/// <summary>
/// <c>main</c> of <c>ticket_graph.py</c> (ticket 37), moved from the <c>Program.cs</c> of <c>Graph/GraphNet</c>: the waves,
/// the frontier and the touch warnings as text, or the Mermaid diagram, or the JSON for an orchestrator. Exit codes 0 valid
/// graph, 2 invalid graph (cycle, unknown reference…) with the reasons on stderr (Invariant 12; the spec factory skill
/// routes on them). The arguments are parsed by <c>Cli/SpecCommand</c>.
/// </summary>
internal static class SpecGraph
{
    public const int Valid = 0;
    public const int Invalid = 2;

    /// <param name="merged">Comma-separated ids of the merged tickets; empty parts are ignored.</param>
    /// <param name="inProgress">Comma-separated ids of the tickets already running.</param>
    /// <param name="mermaid">The diagram instead of the text; <paramref name="json"/> wins over it.</param>
    /// <param name="workingDirectory">What a relative <paramref name="folder"/> is under: the current directory, but in tests.</param>
    public static async Task<int> RunAsync(string folder, string merged, string inProgress, bool mermaid, bool json,
        TextWriter output, TextWriter error, string? workingDirectory = null)
    {
        var (tickets, errors) = TicketGraph.Load(folder, workingDirectory);
        var plan = new List<List<string>>();
        if (errors.Count == 0)
        {
            try
            {
                plan = TicketGraph.Waves(tickets);
            }
            catch (CycleException e)
            {
                errors.Add(e.Message);
            }
        }
        if (errors.Count > 0)
        {
            await error.WriteLineAsync("Graphe invalide :").ConfigureAwait(false);
            foreach (var e in errors)
                await error.WriteLineAsync($"  - {e}").ConfigureAwait(false);
            return Invalid;
        }

        var mergedIds = SplitIds(merged);
        var ready = TicketGraph.Frontier(tickets, mergedIds, SplitIds(inProgress));
        var agents = ready.Where(t => !tickets[t].Human).ToList();
        var humans = ready.Where(t => tickets[t].Human).ToList();
        var warnings = TicketGraph.TouchConflicts(tickets, agents);

        if (json)
        {
            var document = new
            {
                waves = plan,
                frontier = new { agents, humans },
                warnings,
                tickets = tickets.Values.ToDictionary(
                    t => t.Id,
                    t => new { key = t.Key, deps = t.Deps.ToList(), human = t.Human, file = t.Path }),
            };
            // json.dumps(indent=2, ensure_ascii=False): two-space indent, accents and paths written as they are.
            await output.WriteLineAsync(JsonSerializer.Serialize(document, new JsonSerializerOptions
            {
                WriteIndented = true,
                Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
            }).ReplaceLineEndings("\n").Replace("\n", output.NewLine)).ConfigureAwait(false);
        }
        else if (mermaid)
            await output.WriteLineAsync(TicketGraph.Mermaid(tickets, mergedIds, ready).Replace("\n", output.NewLine)).ConfigureAwait(false);
        else
        {
            await output.WriteLineAsync("Vagues (ordre topologique) :").ConfigureAwait(false);
            for (var i = 0; i < plan.Count; i++)
                await output.WriteLineAsync($"  {i + 1}. " + string.Join(", ", plan[i].Select(t => t + (tickets[t].Human ? " [HUMAN]" : ""))))
                    .ConfigureAwait(false);
            await output.WriteLineAsync().ConfigureAwait(false);
            await output.WriteLineAsync($"Frontière (fusionnés : {(mergedIds.Count > 0 ? Repr.List(mergedIds) : "aucun")}) :").ConfigureAwait(false);
            await output.WriteLineAsync($"  -> sous-agents : {(agents.Count > 0 ? Repr.List(agents) : "-")}").ConfigureAwait(false);
            await output.WriteLineAsync($"  -> humain      : {(humans.Count > 0 ? Repr.List(humans) : "-")}").ConfigureAwait(false);
            foreach (var w in warnings)
                await output.WriteLineAsync($"  ! {w}").ConfigureAwait(false);
        }
        return Valid;
    }

    private static HashSet<string> SplitIds(string value) =>
        value.Split(',').Where(s => s.Length > 0).ToHashSet(StringComparer.Ordinal);
}
