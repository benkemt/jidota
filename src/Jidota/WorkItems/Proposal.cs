using System.Numerics;
using Jidota.Spec;

namespace Jidota.WorkItems;

/// <summary>
/// <c>totals</c> and <c>proposal</c> of <c>workitems.py</c> (ticket 40): the counts per type and the story points per epic of
/// a clean plan, and <c>proposal.md</c>, the view the user approves before anything is created — counts, the hierarchy with
/// final titles, priority, points and risk, the dependencies, and one item with every field.
/// </summary>
internal static class Proposal
{
    private static string TypeOf(PyDict tgt, PyValue? level) => Py.Str(PlanRules.Index(PlanRules.Index(tgt["levels"], Py.Str(level)), "type"));

    /// <summary><c>ancestor</c>: the key of the item of <paramref name="level"/> above <paramref name="key"/>, or <c>null</c>.</summary>
    private static PyValue? Ancestor(PyValue key, string level, PyKeyedDict<PyDict> byKey)
    {
        byKey.TryGet(key, out var it);
        while (it is not null && !(it.Get("level") is PyStr { Value: var l } && l == level))
            it = it.Get("parent") is PyStr parent && byKey.TryGet(parent, out var next) ? next : null;
        return it?.Get("key") ?? (it is null ? null : PyValue.None);
    }

    public static PyDict Totals(PyKeyedDict<PyDict> byKey, PyDict tgt)
    {
        var counts = new PyDict();
        foreach (var level in PlanRules.Levels)
        {
            var n = byKey.Values.Count(it => it.Get("level") is PyStr { Value: var l } && l == level);
            if (n > 0)
                counts[TypeOf(tgt, new PyStr(level))] = PyValue.Of(n);
        }
        var perEpic = new PyDict();
        foreach (var it in byKey.Values)
        {
            if (!(it.Get("level") is PyStr { Value: "story" } && Py.IsInt(it.Get("story_points"))))
                continue;
            var epic = Ancestor(it["key"], "epic", byKey);
            PyValue epicKey = Py.Truthy(epic) ? epic! : new PyStr("(existing parent)");
            var title = Py.Str(byKey.TryGet(epicKey, out var epicItem) ? epicItem["title"] : epicKey);
            var points = perEpic.Get(title) is PyInt { Value: var sum } ? sum : BigInteger.Zero;
            perEpic[title] = PyValue.Of(points + Points(it["story_points"]));
        }
        var total = perEpic.Items.Aggregate(BigInteger.Zero, (s, p) => s + ((PyInt)p.Value).Value);
        return new PyDict { ["counts"] = counts, ["story_points_per_epic"] = perEpic, ["story_points"] = PyValue.Of(total) };
    }

    private static BigInteger Points(PyValue value) => value switch
    {
        PyBool b => b.Value ? BigInteger.One : BigInteger.Zero,
        PyInt i => i.Value,
        _ => BigInteger.Zero,
    };

    /// <summary><c>with_children</c>: an Epic or Feature description ends with the list of its child items.</summary>
    public static string WithChildren(PyDict it, Dictionary<string, List<PyDict>> children)
    {
        var description = Py.Truthy(it.Get("description")) ? Py.Str(it.Get("description")) : "";
        var kids = it.Get("key") is PyStr { Value: var key } && children.TryGetValue(key, out var found) ? found : [];
        if (!(it.Get("level") is PyStr { Value: "epic" or "feature" }) || kids.Count == 0)
            return description;
        var rows = string.Concat(kids.Select(k => $"<li>{PlanText.Escape(Py.Str(k["title"]))}</li>"));
        return $"{description}<p><strong>Children</strong></p><ul>{rows}</ul>";
    }

    // f"{'Title':<14} {value}"
    private static string Field(string name, string value) => $"{name,-14} {value}";

    public static string Write(PyDict plan, PyDict tgt, PlanRules.Shape shape, PyDict sums, string? sample)
    {
        var (byKey, children, edges) = (shape.ByKey, shape.Children, shape.Edges);

        string Label(PyValue reference)
        {
            if (Py.IsInt(reference))
                return $"#{Py.Str(reference)} (existing)";
            byKey.TryGet(reference, out var item);
            return $"{TypeOf(tgt, item!["level"])} — {Py.Str(item["title"])}";
        }

        string Or(PyValue? value) => Py.Truthy(value) ? Py.Str(value) : Py.Str(tgt["project"]);

        var lines = new List<string>
        {
            $"# Proposal — {Py.Str(tgt["document"])}", "",
            $"Azure DevOps: {Py.Str(tgt["org"])}/{Py.Str(tgt["project"])} (process {Py.Str(tgt["process"])})  ",
            $"Area: {Or(plan.Get("area"))} · Iteration: {Or(plan.Get("iteration"))}", "",
            "## Counts", "", "| Type | Items |", "|---|---|",
        };
        var counts = PlanRules.Dict(sums["counts"]);
        lines.AddRange(counts.Items.Select(c => $"| {c.Key} | {Py.Str(c.Value)} |"));
        var perEpic = PlanRules.Dict(sums["story_points_per_epic"]);
        if (perEpic.Count > 0)
        {
            lines.AddRange(["", "| Epic | Story points |", "|---|---|"]);
            lines.AddRange(perEpic.Items.Select(e => $"| {e.Key} | {Py.Str(e.Value)} |"));
            lines.Add($"| **Total** | **{Py.Str(sums["story_points"])}** |");
        }
        lines.AddRange(["", "## Hierarchy", ""]);

        void Walk(PyDict it, int depth)
        {
            var wtype = TypeOf(tgt, it["level"]);
            var facts = new List<string>();
            if (it.Contains("priority"))
                facts.Add($"P{Py.Str(it["priority"])}");
            if (it.Contains("story_points"))
                facts.Add($"{Py.Str(it["story_points"])} pts");
            if (it.Contains("risk"))
                facts.Add($"Risk {Py.Str(it["risk"])}");
            var under = Py.IsInt(it.Get("parent")) ? $" (under #{Py.Str(it["parent"])})" : "";
            lines.Add($"{new string(' ', 2 * depth)}- **{wtype}** — {Py.Str(it["title"])} · {string.Join(" · ", facts)}{under}");
            var key = Py.Str(it["key"]);
            foreach (var kid in children.GetValueOrDefault(key) ?? [])
                Walk(kid, depth + 1);
        }

        foreach (var it in byKey.Values)
            if (it.Get("parent") is not PyStr)
                Walk(it, 0);

        if (edges.Count > 0)
        {
            lines.AddRange(["", "## Dependencies", "", "Predecessor → successor: the successor waits for the predecessor.", ""]);
            lines.AddRange(edges.Select(e => $"- {Label(e.Pred)} → {Label(e.Succ)}"));
        }

        var stories = byKey.Values.Where(it => it.Get("level") is PyStr { Value: "story" }).ToList();
        PyDict? chosen;
        if (!string.IsNullOrEmpty(sample))
            chosen = byKey.TryGet(new PyStr(sample), out var picked) ? picked : null;
        else
            chosen = stories.Count > 0 ? stories[0] : byKey.Values.First();
        if (chosen is { Count: > 0 })
        {
            var wtype = TypeOf(tgt, chosen["level"]);
            var parent = chosen.Get("parent") ?? PyValue.None;
            var parentText = Py.IsInt(parent) ? $"#{Py.Str(parent)}"
                : byKey.TryGet(parent, out var parentItem) ? $"{TypeOf(tgt, parentItem["level"])} — {Py.Str(parentItem["title"])}"
                : "(none)";
            lines.AddRange(["", $"## Sample {wtype}", "", "```",
                Field("Title", Py.Str(chosen["title"])), Field("Parent", parentText), Field("State", "New")]);
            foreach (var (k, name) in new[] { ("value_area", "Value Area"), ("story_points", "Story Points"), ("priority", "Priority"), ("risk", "Risk") })
                if (chosen.Contains(k))
                    lines.Add(Field(name, Py.Str(chosen[k])));
            var key = chosen["key"];
            foreach (var (name, refs) in new[]
                     {
                         ("Predecessors", edges.Where(e => Py.Eq(e.Succ, key)).Select(e => e.Pred).ToList()),
                         ("Successors", edges.Where(e => Py.Eq(e.Pred, key)).Select(e => e.Succ).ToList()),
                     })
                if (refs.Count > 0)
                    lines.Add(Field(name, string.Join("; ", refs.Select(Label))));
            lines.AddRange([Field("Tags", "(none)"), "```", "", "**Description**", "", PlanText.ToText(WithChildren(chosen, children))]);
            if (Py.Truthy(chosen.Get("acceptance_criteria")))
                lines.AddRange(["", "**Acceptance Criteria**", "", PlanText.ToText(Py.Str(chosen["acceptance_criteria"]))]);
            lines.AddRange(["", "**Sources**", ""]);
            lines.AddRange(PlanRules.Iterate(chosen.Get("sources") ?? new PyList()).Select(s => $"- {Py.Str(s)}"));
        }
        return PyText.RStrip(string.Join("\n", lines)) + "\n";
    }
}
