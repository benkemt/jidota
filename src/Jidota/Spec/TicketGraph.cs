namespace Jidota.Spec;

/// <summary>The graph has a cycle; the message is the one of <c>ticket_graph.py</c>.</summary>
internal sealed class CycleException(IReadOnlyList<string> cycle)
    : Exception($"cycle détecté : {string.Join(" -> ", cycle)}")
{
    public IReadOnlyList<string> Cycle { get; } = cycle;
}

/// <summary>
/// The ticket graph of the spec factory (ticket 37), moved from <c>Graph/GraphNet</c>, the .NET port of
/// <c>ticket_graph.py</c>: same rules, same messages (in French, as the script writes them), same exit codes
/// (Invariant 12). <c>Graph/PyGraph</c> stays as the prototype.
/// </summary>
internal static class TicketGraph
{
    /// <summary>
    /// Reads the tickets of <paramref name="folder"/> and resolves their dependencies: the tickets and the errors. A missing
    /// folder has no ticket, as Python's <c>glob</c> finds none.
    /// </summary>
    /// <param name="workingDirectory">What a relative <paramref name="folder"/> is under: the current directory, but in tests.
    /// The path of each ticket keeps <paramref name="folder"/> as given, as the script prints it.</param>
    public static (Dictionary<string, Ticket> Tickets, List<string> Errors) Load(string folder, string? workingDirectory = null)
    {
        var errors = new List<string>();
        var tickets = new Dictionary<string, Ticket>(StringComparer.Ordinal);
        var directory = Path.Combine(workingDirectory ?? Environment.CurrentDirectory, folder);
        IEnumerable<(string Shown, string Read)> files = Directory.Exists(directory)
            ? Directory.EnumerateFiles(directory)
                .Where(p => Path.GetExtension(p).Equals(".md", StringComparison.OrdinalIgnoreCase))
                .Select(p => (Shown: Path.Combine(folder, Path.GetFileName(p)).Replace(Path.AltDirectorySeparatorChar, Path.DirectorySeparatorChar), Read: p))
                .OrderBy(p => p.Shown, StringComparer.Ordinal)
            : [];

        foreach (var (shown, read) in files)
        {
            Ticket t;
            try
            {
                t = TicketParser.Parse(read, shown);
            }
            catch (TicketFormatException e)
            {
                errors.Add(e.Message);
                continue;
            }
            if (tickets.ContainsKey(t.Id))
                errors.Add($"id en double : {t.Id}");
            tickets[t.Id] = t;
        }

        // A dependency may name the local id (T1) or the tracker key (ABB-33).
        var alias = tickets.Values.ToDictionary(t => t.Id, t => t.Id, StringComparer.Ordinal);
        foreach (var t in tickets.Values.Where(t => t.Key is not null))
            alias[t.Key!] = t.Id;

        foreach (var t in tickets.Values)
        {
            foreach (var reference in t.DependsOn)
            {
                if (!alias.TryGetValue(reference, out var target))
                    errors.Add($"{t.Id}: dépend de '{reference}', inconnu dans ce lot");
                else if (target == t.Id)
                    errors.Add($"{t.Id}: dépend de lui-même");
                else
                    t.Deps.Add(target);
            }
        }

        var branches = tickets.Values.Select(t => t.StartBranch).Distinct().ToList();
        if (branches.Count > 1)
            errors.Add($"start_branch incohérentes : {Repr.List(branches.Select(b => b ?? "None"))}");
        return (tickets, errors);
    }

    /// <summary>The successive waves: each wave depends only on the waves before it. Throws <see cref="CycleException"/>.</summary>
    public static List<List<string>> Waves(IReadOnlyDictionary<string, Ticket> tickets)
    {
        var result = new List<List<string>>();
        var placed = new HashSet<string>(StringComparer.Ordinal);
        while (placed.Count < tickets.Count)
        {
            var ready = tickets.Values
                .Where(t => !placed.Contains(t.Id) && t.Deps.All(placed.Contains))
                .Select(t => t.Id)
                .Order(StringComparer.Ordinal)
                .ToList();
            if (ready.Count == 0)
                throw new CycleException(FindCycle(tickets, placed));
            result.Add(ready);
            placed.UnionWith(ready);
        }
        return result;
    }

    /// <summary>
    /// Every ticket left has at least one dependency not placed: following the smallest one always comes back to a ticket
    /// already seen. The path is given in the direction dependency -> dependent. Unlike <c>graphlib</c>, whose path depends
    /// on the iteration order of sets, it is always the same.
    /// </summary>
    private static List<string> FindCycle(IReadOnlyDictionary<string, Ticket> tickets, HashSet<string> placed)
    {
        var path = new List<string>();
        var node = tickets.Keys.Where(id => !placed.Contains(id)).Order(StringComparer.Ordinal).First();
        while (!path.Contains(node))
        {
            path.Add(node);
            node = tickets[node].Deps.First(d => !placed.Contains(d));
        }
        var cycle = path[path.IndexOf(node)..];
        cycle.Add(node);
        cycle.Reverse();
        return cycle;
    }

    /// <summary>The tickets not started whose dependencies are all merged.</summary>
    public static List<string> Frontier(
        IReadOnlyDictionary<string, Ticket> tickets, ISet<string> merged, ISet<string> inProgress) =>
        tickets.Values
            .Where(t => !merged.Contains(t.Id) && !inProgress.Contains(t.Id) && t.Deps.IsSubsetOf(merged))
            .Select(t => t.Id)
            .Order(StringComparer.Ordinal)
            .ToList();

    /// <summary>Files changed by several tickets started at the same time (a merge conflict to come).</summary>
    public static List<string> TouchConflicts(IReadOnlyDictionary<string, Ticket> tickets, IReadOnlyList<string> ids)
    {
        var warnings = new List<string>();
        for (var i = 0; i < ids.Count; i++)
        {
            for (var j = i + 1; j < ids.Count; j++)
            {
                var (a, b) = (ids[i], ids[j]);
                var common = tickets[a].Touches.Intersect(tickets[b].Touches).ToList();
                if (common.Count > 0)
                    warnings.Add($"{a} et {b} touchent tous les deux {Repr.List(common)}");
            }
        }
        return warnings;
    }

    public static string Mermaid(IReadOnlyDictionary<string, Ticket> tickets, ISet<string> merged, IReadOnlyList<string> ready)
    {
        var lines = new List<string> { "graph LR" };
        foreach (var t in tickets.Values)
        {
            var label = $"{t.Id} {t.Key}".Trim();
            lines.Add(t.Human ? $"    {t.Id}[/\"{label}\"/]" : $"    {t.Id}[\"{label}\"]");
        }
        foreach (var t in tickets.Values)
        {
            foreach (var d in t.Deps)
                lines.Add($"    {d} --> {t.Id}");
        }
        lines.Add("    classDef merged fill:#d3f9d8,stroke:#2b8a3e");
        lines.Add("    classDef ready fill:#fff3bf,stroke:#e67700");
        if (merged.Count > 0)
            lines.Add($"    class {string.Join(',', merged.Order(StringComparer.Ordinal))} merged");
        if (ready.Count > 0)
            lines.Add($"    class {string.Join(',', ready)} ready");
        return string.Join('\n', lines);
    }
}

/// <summary>A list written as Python writes it (<c>['T1', 'T3']</c>), to keep the messages of the script.</summary>
internal static class Repr
{
    public static string List(IEnumerable<string> items) =>
        "[" + string.Join(", ", items.Order(StringComparer.Ordinal).Select(s => $"'{s}'")) + "]";
}
