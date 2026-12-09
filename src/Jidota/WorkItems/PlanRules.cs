using System.Numerics;
using System.Text;
using Jidota.Spec;

namespace Jidota.WorkItems;

/// <summary>
/// The rules of the workitems skill (<c>skills/workitems/SKILL.md</c>), ported from <c>validate</c> of <c>workitems.py</c>
/// as written (ticket 40): hierarchy, titles, description skeletons, acceptance criteria, story points, priority
/// derivation, risk and value area against the process, no tags, Predecessor / Successor links, and every
/// <c>file:line</c> against the repository. Each rule gives the message of the script, in the script's order: the session
/// that writes the plan reads them (Invariant 12).
/// </summary>
internal static class PlanRules
{
    public static readonly string[] Levels = ["epic", "feature", "story", "task"];

    private static readonly Dictionary<string, string[]> LevelKeys = new(StringComparer.Ordinal)
    {
        ["epic"] = ["priority", "value_area"],
        ["feature"] = ["priority", "value_area"],
        ["story"] = ["priority", "value_area", "acceptance_criteria", "story_points", "risk"],
        ["task"] = ["priority"],
    };

    private static readonly string[] CommonKeys = ["key", "level", "parent", "title", "description", "sources", "predecessors", "successors"];

    private static readonly Dictionary<string, string[]> Skeleton = new(StringComparer.Ordinal)
    {
        ["epic"] = ["Problem", "Scope"],
        ["feature"] = ["Problem", "Scope", "Done when"],
        ["story"] = ["As a", "I want", "so that", "Current situation", "Paths involved", "Background", "Out of scope"],
        ["task"] = ["Location", "Current code", "Consequence in production", "Expected change"],
    };

    private static readonly int[] Points = [1, 2, 3, 5, 8];
    private const int AcMin = 4, AcMax = 8;
    private const int TitleSoftMax = 90, TitleMax = 255;
    private const string Tags = "System.Tags";

    /// <summary>The key, levels per field of LEVEL_KEYS (<c>target</c> maps the same keys).</summary>
    public static IReadOnlyList<string> KeysOf(string level) => LevelKeys[level];

    /// <summary>A dependency (predecessor, successor): a key of the plan (<see cref="PyStr"/>) or an existing id.</summary>
    internal sealed record Edge(PyValue Pred, PyValue Succ)
    {
        public bool Same(Edge other) => Py.Eq(Pred, other.Pred) && Py.Eq(Succ, other.Succ);
    }

    /// <summary>What <c>validate</c> returns besides the messages: the items by key, the children of each key, the dependencies.</summary>
    internal sealed record Shape(PyKeyedDict<PyDict> ByKey, Dictionary<string, List<PyDict>> Children, List<Edge> Edges);

    /// <summary>Thrown where the script raised <c>PlanInvalid</c> inside <c>validate</c>: a plan with no items.</summary>
    internal sealed class NoItemsException() : Exception("plan.json has no items");

    // --- accessors with Python's failures ------------------------------------------------------------------------------

    /// <summary>A value <c>.get</c> is called on: a dict, else Python's <c>AttributeError</c>.</summary>
    public static PyDict Dict(PyValue? value) =>
        value as PyDict ?? throw new PyShapeException($"'{Py.TypeName(value ?? PyValue.None)}' object has no attribute 'get'");

    /// <summary><c>value[key]</c> on a value that must be a dict.</summary>
    public static PyValue Index(PyValue? value, string key) =>
        value is PyDict d ? d[key] : throw new PyShapeException($"'{Py.TypeName(value ?? PyValue.None)}' object is not subscriptable");

    /// <summary>A value iterated with <c>for … in</c>: a list (a dict gives its keys, a string its characters).</summary>
    public static IEnumerable<PyValue> Iterate(PyValue? value) => value switch
    {
        PyList l => l.Items,
        PyDict d => d.Keys.Select(k => (PyValue)new PyStr(k)),
        PyStr s => Py.EnumerateCodePoints(s.Value).Select(c => (PyValue)new PyStr(char.ConvertFromUtf32(c))),
        _ => throw new PyShapeException($"'{Py.TypeName(value ?? PyValue.None)}' object is not iterable"),
    };

    /// <summary><c>value in container</c>: an element of a list, a key of a dict, a substring of a string.</summary>
    public static bool In(PyValue value, PyValue container) => container switch
    {
        PyList l => l.Items.Any(item => Py.Eq(value, item)),
        PyDict d => value is PyStr s && d.Contains(s.Value),
        PyStr s => value is PyStr v
            ? s.Value.Contains(v.Value, StringComparison.Ordinal)
            : throw new PyShapeException($"'in <string>' requires string as left operand, not {Py.TypeName(value)}"),
        _ => throw new PyShapeException($"argument of type '{Py.TypeName(container)}' is not iterable"),
    };

    /// <summary><c>', '.join(values)</c>: every value a string, else Python's <c>TypeError</c>.</summary>
    private static string JoinStr(IEnumerable<PyValue> values)
    {
        var parts = new List<string>();
        foreach (var (value, i) in values.Select((v, i) => (v, i)))
            parts.Add(value is PyStr s ? s.Value : throw new PyShapeException($"sequence item {i}: expected str instance, {Py.TypeName(value)} found"));
        return string.Join(", ", parts);
    }

    private static string Lower(string text) => text.ToLowerInvariant();

    // --- validate --------------------------------------------------------------------------------------------------------

    public static (List<string> Errors, List<string> Warnings, Shape Shape) Validate(PyValue planValue, PyValue tgtValue, Repo repo)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var tgt = Dict(tgtValue);
        var levels = tgt["levels"];
        var document = PyPath.Name(Py.Str(tgt["document"]));
        var hasFeature = Py.Truthy(Index(Index(levels, "feature"), "type"));
        var parentLevel = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["feature"] = "epic", ["story"] = hasFeature ? "feature" : "epic", ["task"] = "story",
        };
        var plan = Dict(planValue);
        var items = plan.Get("items");
        if (items is not PyList { Items.Count: > 0 } itemList)
            throw new NoItemsException();
        foreach (var key in plan.Keys)
            if (key is not ("source" or "area" or "iteration" or "items"))
                errors.Add($"plan: unknown key '{key}'");
        foreach (var (key, paths) in new[] { ("area", tgt["areas"]), ("iteration", tgt["iterations"]) })
            if (Py.Truthy(plan.Get(key)) && !In(plan[key], paths))
                errors.Add($"plan: {key} '{Py.Str(plan[key])}' is not a path of {Py.Str(tgt["project"])}");

        var byKey = new PyKeyedDict<PyDict>();
        var titles = new Dictionary<string, string>(StringComparer.Ordinal);
        var children = new Dictionary<string, List<PyDict>>(StringComparer.Ordinal);
        for (var i = 0; i < itemList.Items.Count; i++)
        {
            var it = Dict(itemList.Items[i]);
            var key = it.Get("key") ?? PyValue.None;
            var where = key is PyStr { Value.Length: > 0 } named ? named.Value : $"items[{i}]";
            if (!Py.IsStr(key, out var keyText) || !PlanText.Key.IsMatch(keyText))
                errors.Add($"{where}: key must be letters, digits, '-' or '_'");
            else if (byKey.Contains(key))
                errors.Add($"{where}: duplicate key");
            var levelValue = it.Get("level") ?? PyValue.None;
            if (levelValue is not PyStr { Value: var level } || !Levels.Contains(level))
            {
                errors.Add($"{where}: level must be one of {string.Join(", ", Levels)}");
                continue;
            }
            var info = Index(levels, level);
            if (!Py.Truthy(Index(info, "type")))
            {
                errors.Add($"{where}: the {Py.Str(tgt["process"])} process has no work item type for level {level}");
                continue;
            }
            var wtype = Py.Str(Index(info, "type"));
            byKey.Set(key, it);

            foreach (var k in it.Keys)
            {
                if (k is "tags" or Tags)
                    errors.Add($"{where}: tags are never set");
                else if (!CommonKeys.Contains(k) && !LevelKeys[level].Contains(k))
                    errors.Add($"{where}: '{k}' is not allowed on a {level}");
            }

            var parent = it.Get("parent") ?? PyValue.None;
            if (level == "epic" && parent is not PyNone && !Py.IsInt(parent))
                errors.Add($"{where}: an epic's parent is null or an existing work item id");
            else if (level != "epic")
            {
                if (parent is PyBool or PyNone)
                    errors.Add($"{where}: parent is required (a key of the plan or an existing work item id)");
                else if (parent is PyStr { Value: var parentKey })
                {
                    if (!byKey.TryGet(parent, out var p))
                        errors.Add($"{where}: parent '{parentKey}' must be a key listed before this item");
                    else if (!(p.Get("level") is PyStr { Value: var pl } && pl == parentLevel[level]))
                        errors.Add($"{where}: the parent of a {level} is a {parentLevel[level]}, '{parentKey}' is a {Py.Str(p.Get("level"))}");
                    else
                    {
                        if (!children.TryGetValue(parentKey, out var kids))
                            children[parentKey] = kids = [];
                        kids.Add(it);
                    }
                }
                else if (!Py.IsInt(parent))
                    errors.Add($"{where}: parent must be a key or a work item id");
            }

            var title = it.Get("title");
            if (!Py.IsStr(title, out var titleText) || PyText.Strip(titleText).Length == 0)
                errors.Add($"{where}: title is required");
            else
            {
                var t = PyText.Strip(titleText);
                if (t != titleText)
                    errors.Add($"{where}: title has leading or trailing spaces");
                var length = Py.Len(t);
                if (length > TitleMax)
                    errors.Add($"{where}: title is {length} characters, Azure DevOps takes {TitleMax}");
                else if (length > TitleSoftMax)
                    warnings.Add($"{where}: title is {length} characters, aim for {TitleSoftMax}");
                if (t.EndsWith('.'))
                    errors.Add($"{where}: title ends with a period");
                if (PlanText.IsNumbered(t))
                    errors.Add($"{where}: title carries a number or an identifier: {t}");
                if (titles.TryGetValue(Lower(t), out var same))
                    errors.Add($"{where}: same title as {same}");
                titles.TryAdd(Lower(t), where);
                var firstWord = SplitWords(t)[0];
                var first = Lower(firstWord);
                if (level == "story" && PlanText.StoryVerbsError.Contains(first))
                    errors.Add($"{where}: a story title states a result, not an activity: {t}");
                else if (level == "story" && PlanText.StoryVerbsWarn.Contains(first))
                    warnings.Add($"{where}: story title starts with '{firstWord}', is it a task?");
            }

            var descriptionValue = it.Get("description");
            var text = Py.IsStr(descriptionValue, out var description) ? PlanText.ToText(description) : "";
            if (text.Length == 0)
                errors.Add($"{where}: description is required");
            else
            {
                var low = Lower(text);
                var missing = Skeleton[level].Where(b => !low.Contains(Lower(b), StringComparison.Ordinal)).ToList();
                if (missing.Count > 0)
                    errors.Add($"{where}: description lacks {string.Join(", ", missing)}");
                if (level is "epic" or "feature" && PlanText.CodeStart.IsMatch(description))
                    warnings.Add($"{where}: no code detail in an {level} description");
                CheckSelfContained(where, description, document, errors, warnings);
                if (repo.Ok)
                {
                    var refs = CheckRefs(where, text, repo, errors, warnings);
                    if (level == "task")
                        CheckQuotes(where, description, refs.Count > 0 ? refs[0] : null, repo, errors, warnings);
                }
            }

            var sources = it.Get("sources");
            if (sources is not PyList { Items.Count: > 0 } sourceList
                || !sourceList.Items.All(s => s is PyStr { Value: var v } && PyText.Strip(v).Length > 0))
                errors.Add($"{where}: sources must list where each fact comes from");

            var fields = Dict(Index(info, "fields"));
            foreach (var k in LevelKeys[level])
            {
                if (it.Contains(k) && !fields.Contains(k))
                    errors.Add($"{where}: {wtype} has no field for {k} in {Py.Str(tgt["process"])}");
                else if (!it.Contains(k) && fields.Contains(k))
                    errors.Add($"{where}: {k} is required on a {level}");
            }
            if (it.Contains("priority") && fields.Contains("priority"))
            {
                var p = it["priority"];
                var allowed = Allowed(fields, "priority", ["1", "2", "3", "4"]);
                var shown = Iterate(allowed).Select(Py.Str).ToList();
                if (p is PyBool || !Py.IsInt(p) || !shown.Contains(Py.Str(p)))
                    errors.Add($"{where}: priority must be one of {string.Join(", ", shown)}");
            }
            if (it.Contains("value_area") && fields.Contains("value_area"))
            {
                var allowed = Allowed(fields, "value_area", ["Architectural", "Business"]);
                if (!In(it["value_area"], allowed))
                    errors.Add($"{where}: value_area must be one of {JoinStr(Iterate(allowed))}");
            }
            if (level == "story")
            {
                if (it.Contains("risk") && fields.Contains("risk"))
                {
                    var allowed = Allowed(fields, "risk", ["1 - High", "2 - Medium", "3 - Low"]);
                    if (!In(it["risk"], allowed))
                        errors.Add($"{where}: risk must be one of {JoinStr(Iterate(allowed))}");
                }
                if (it.Contains("story_points"))
                {
                    var sp = it["story_points"];
                    if (sp is PyBool || !Points.Any(n => Py.Eq(sp, new PyInt(n))))
                        errors.Add($"{where}: story_points must be one of {string.Join(", ", Points)}");
                    else if (Py.Eq(sp, new PyInt(Points[^1])))
                        warnings.Add($"{where}: 8 points, consider splitting the story");
                }
                var acValue = it.Get("acceptance_criteria");
                if (Py.IsStr(acValue, out var ac))
                {
                    var n = PlanText.ListItem.Count(ac);
                    if (!PlanText.OrderedList.IsMatch(ac))
                        errors.Add($"{where}: acceptance_criteria must be a numbered list (<ol>)");
                    if (n is < AcMin or > AcMax)
                        errors.Add($"{where}: {n} acceptance criteria, {AcMin} to {AcMax} expected");
                    var banned = PlanText.AcBanned.Matches(PlanText.ToText(ac)).Select(m => Lower(m.Groups[1].Value)).Distinct()
                        .Order(Py.CodePointOrder).ToList();
                    if (banned.Count > 0)
                        errors.Add($"{where}: acceptance criteria use banned words: {string.Join(", ", banned)}");
                    CheckSelfContained($"{where} acceptance criteria", ac, document, errors, warnings);
                    if (repo.Ok)
                        CheckRefs(where, PlanText.ToText(ac), repo, errors, warnings);
                }
                else if (it.Contains("acceptance_criteria"))
                    errors.Add($"{where}: acceptance_criteria must be an HTML string");
            }
        }

        // hierarchy shape and priority derivation
        foreach (var (keyValue, it) in byKey.Items)
        {
            var key = Py.Str(keyValue);
            var level = Py.Str(it.Get("level"));
            var kids = keyValue is PyStr { Value: var k } && children.TryGetValue(k, out var found) ? found : [];
            var childLevel = level switch
            {
                "epic" => hasFeature ? "feature" : "story",
                "feature" => "story",
                "story" => "task",
                _ => null,
            };
            if (childLevel is not null && kids.Count == 0)
                errors.Add($"{key}: a {level} without any {childLevel}");
            if (level == "story" && kids.Count > 6)
                warnings.Add($"{key}: {kids.Count} tasks, split the story (2 to 6)");
            if (level == "epic" && kids.Count > 0 && kids.Count is not (>= 3 and <= 10) && childLevel == "feature")
                warnings.Add($"{key}: {kids.Count} features, 3 to 10 expected per epic");
            var prios = kids.Select(kid => kid.Get("priority")).Where(Py.IsInt).Select(p => p!).ToList();
            if (prios.Count > 0 && Py.IsInt(it.Get("priority")) && !Py.Eq(it["priority"], Py.Min(prios)))
                errors.Add($"{key}: priority {Py.Str(it["priority"])}, its most severe child has {Py.Str(Py.Min(prios))}");
        }
        var epics = byKey.Values.Count(it => it.Get("level") is PyStr { Value: "epic" });
        if (epics > 3)
            warnings.Add($"{epics} epics, 1 to 3 expected per document");

        var edges = Dependencies(byKey, errors, warnings);
        return (errors, warnings, new Shape(byKey, children, edges));
    }

    // fields[key]["allowed"] or the default
    private static PyValue Allowed(PyDict fields, string key, string[] fallback)
    {
        var allowed = Index(fields[key], "allowed");
        return Py.Truthy(allowed) ? allowed : new PyList([.. fallback.Select(v => (PyValue)new PyStr(v))]);
    }

    /// <summary><c>str.split()</c>: the words between runs of white space.</summary>
    private static List<string> SplitWords(string text)
    {
        var words = new List<string>();
        var word = new StringBuilder();
        foreach (var c in text)
        {
            if (PyText.IsSpace(c))
            {
                if (word.Length > 0)
                    words.Add(word.ToString());
                word.Clear();
            }
            else
                word.Append(c);
        }
        if (word.Length > 0)
            words.Add(word.ToString());
        return words;
    }

    /// <summary><c>check_self_contained</c>: an item says what the document found; it never sends the reader to the document.</summary>
    private static void CheckSelfContained(string where, string value, string document, List<string> errors, List<string> warnings)
    {
        if (Lower(PlanText.ToText(value)).Contains(Lower(document), StringComparison.Ordinal))
            errors.Add($"{where}: cites the source document {document}, write what it says instead");
        var prose = PlanText.NotAnId.Replace(PlanText.ToText(PlanText.Code.Replace(value, " ")), "");
        var pointers = PlanText.DocPointer.Matches(prose).Select(m => m.Value).ToList();
        if (pointers.Count > 0)
            errors.Add($"{where}: '{string.Join(", ", pointers)}' sends the reader to the document, " +
                       "write the information itself and keep the reference in sources");
        var ids = PlanText.FindingId.Matches(prose).Select(m => m.Value).Distinct().Order(Py.CodePointOrder).ToList();
        if (ids.Count > 0)
            warnings.Add($"{where}: {string.Join(", ", ids)} mean nothing without the document, " +
                         "say what was found and keep the identifier in sources");
    }

    /// <summary><c>check_refs</c>: every <c>file:line</c> must exist; returns the references resolved to a single file.</summary>
    private static List<(string File, BigInteger Start, BigInteger End)> CheckRefs(string where, string text, Repo repo, List<string> errors,
        List<string> warnings)
    {
        var resolved = new List<(string, BigInteger, BigInteger)>();
        foreach (System.Text.RegularExpressions.Match m in PlanText.FileRef.Matches(text))
        {
            var reference = m.Groups[1].Value;
            var start = PyText.Integer(m.Groups[2].Value);
            var end = m.Groups[3].Success ? PyText.Integer(m.Groups[3].Value) : start;
            var files = repo.Resolve(reference);
            if (files.Count == 0)
            {
                warnings.Add($"{where}: {reference} is not a file of this repository, {reference}:{start} not verified");
                continue;
            }
            if (files.Count > 1)
            {
                warnings.Add($"{where}: {reference} matches {files.Count} files ({string.Join(", ", files.Take(3))}), give a longer path");
                continue;
            }
            var count = repo.Lines(files[0]).Count;
            if (start < 1 || end < start || end > count)
            {
                var range = m.Groups[3].Success ? "-" + m.Groups[3].Value : "";
                errors.Add($"{where}: {reference}:{m.Groups[2].Value}{range} is outside {files[0]} ({count} lines)");
                continue;
            }
            resolved.Add((files[0], start, end));
        }
        return resolved;
    }

    private const int QuoteSlack = 3;

    /// <summary><c>check_quotes</c>: the code a Task quotes must be at the location it names, give or take three lines.</summary>
    private static void CheckQuotes(string where, string description, (string File, BigInteger Start, BigInteger End)? location, Repo repo,
        List<string> errors, List<string> warnings)
    {
        var blocks = PlanText.Pre.Matches(description).Select(m => m.Groups[1].Value).ToList();
        if (blocks.Count == 0)
        {
            warnings.Add($"{where}: Current code quotes no <pre> block");
            return;
        }
        if (location is not var (rel, start, end))
            return;
        var lines = repo.Lines(rel);
        var from = (int)BigInteger.Max(start - 1 - QuoteSlack, 0);
        var to = (int)BigInteger.Min(end + QuoteSlack, lines.Count);
        var window = lines.Skip(from).Take(Math.Max(0, to - from)).Select(PlanText.Norm).ToList();
        foreach (var block in blocks)
        {
            foreach (var line in PyText.SplitLines(PyText.Unescape(PlanText.Tag.Replace(block, ""))))
            {
                var s = PlanText.Norm(line);
                if (s.Length == 0 || s.Trim('.', '…', ' ').Length == 0 || s.StartsWith("...", StringComparison.Ordinal) || s.StartsWith('…'))
                    continue;
                if (!window.Any(w => w.Contains(s, StringComparison.Ordinal)))
                    errors.Add($"{where}: quoted line not found at {rel}:{start}-{end}: {PyText.Head(s, 80)}");
            }
        }
    }

    // --- dependencies --------------------------------------------------------------------------------------------------

    /// <summary>
    /// <c>lineage</c>: the keys above an item, following parent keys. The script loops for ever on a parent chain that comes
    /// back on itself (possible only in a plan that already breaks the parent rule); this stops there.
    /// </summary>
    private static HashSet<string> Lineage(PyValue key, PyKeyedDict<PyDict> byKey)
    {
        var lineage = new HashSet<string>(StringComparer.Ordinal);
        byKey.TryGet(key, out var it);
        while (it is not null && it.Get("parent") is PyStr { Value: var parent } && lineage.Add(parent))
            it = byKey.TryGet(new PyStr(parent), out var next) ? next : null;
        return lineage;
    }

    /// <summary><c>find_cycle</c>: the first cycle a depth-first walk of the key-to-key links meets, from the first link listed.</summary>
    private static List<string>? FindCycle(List<Edge> edges)
    {
        var order = new List<string>();
        var graph = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var edge in edges)
        {
            if (edge is not { Pred: PyStr a, Succ: PyStr b })
                continue;
            if (!graph.TryGetValue(a.Value, out var next))
            {
                graph[a.Value] = next = [];
                order.Add(a.Value);
            }
            next.Add(b.Value);
        }
        var state = new Dictionary<string, int>(StringComparer.Ordinal);

        List<string>? Visit(string node, List<string> path)
        {
            state[node] = 1;
            foreach (var nxt in graph.GetValueOrDefault(node) ?? [])
            {
                if (state.GetValueOrDefault(nxt) == 1)
                    return [.. path.Skip(path.IndexOf(nxt)), nxt];
                if (state.GetValueOrDefault(nxt) == 0 && Visit(nxt, [.. path, nxt]) is { } cycle)
                    return cycle;
            }
            state[node] = 2;
            return null;
        }

        foreach (var node in order)
            if (state.GetValueOrDefault(node) == 0 && Visit(node, [node]) is { } cycle)
                return cycle;
        return null;
    }

    /// <summary><c>dependencies</c>: predecessor / successor links as (predecessor, successor), a key of the plan or an existing id.</summary>
    private static List<Edge> Dependencies(PyKeyedDict<PyDict> byKey, List<string> errors, List<string> warnings)
    {
        var edges = new List<Edge>();
        foreach (var (keyValue, it) in byKey.Items)
        {
            var key = Py.Str(keyValue);
            foreach (var (field, forward) in new[] { ("predecessors", false), ("successors", true) })
            {
                if (!it.Contains(field))
                    continue;
                if (it[field] is not PyList { Items.Count: > 0 } refs)
                {
                    errors.Add($"{key}: {field} must be a non-empty list of keys or work item ids");
                    continue;
                }
                foreach (var reference in refs.Items)
                {
                    if (reference is PyBool || reference is not (PyStr or PyInt))
                        errors.Add($"{key}: {field} holds {Py.Repr(reference)}, a key of the plan or a work item id is expected");
                    else if (Py.Eq(reference, keyValue))
                        errors.Add($"{key}: an item cannot be its own {field[..^1]}");
                    else if (reference is PyStr name && !byKey.Contains(reference))
                        errors.Add($"{key}: {field} names '{name.Value}', no such key");
                    else
                    {
                        var edge = forward ? new Edge(keyValue, reference) : new Edge(reference, keyValue);
                        if (edges.Any(e => e.Same(edge)))
                            warnings.Add($"{Py.Str(edge.Pred)} -> {Py.Str(edge.Succ)}: dependency given twice");
                        else
                            edges.Add(edge);
                    }
                }
            }
        }
        foreach (var (pred, succ) in edges)
        {
            if (pred is not PyStr p || succ is not PyStr s)
                continue;
            byKey.TryGet(pred, out var predItem);
            byKey.TryGet(succ, out var succItem);
            if (Lineage(succ, byKey).Contains(p.Value) || Lineage(pred, byKey).Contains(s.Value))
                errors.Add($"{p.Value} -> {s.Value}: one contains the other, the parent link already orders them");
            else if (!Py.Eq(predItem!["level"], succItem!["level"]))
                warnings.Add($"{p.Value} -> {s.Value}: a {Py.Str(predItem["level"])} before a {Py.Str(succItem["level"])}, " +
                             "dependencies usually link items of one level");
        }
        if (FindCycle(edges) is { } cycle)
            errors.Add($"dependency cycle: {string.Join(" -> ", cycle)}");
        return edges;
    }
}
