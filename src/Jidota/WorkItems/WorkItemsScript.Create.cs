using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.WorkItems;

/// <summary>
/// <c>jidota workitems create</c>, ported from <c>create</c> of <c>workitems.py</c> (ticket 41): the write half of the skill.
/// It creates the items of exactly the plan the user approved, top-down, each with its parent link, then adds the Predecessor /
/// Successor links, always on a new item; it records each created id in <c>created.json</c> and each link in
/// <c>links.json</c> as it goes, stops at the first error and resumes where it stopped on the next call.
/// </summary>
internal sealed partial class WorkItemsScript
{
    /// <summary><c>urllib.parse.quote</c>: every character but letters, digits, <c>_.-~</c> and <c>/</c> percent-encoded in UTF-8.</summary>
    private static string Quote(string text) => Uri.EscapeDataString(text).Replace("%2F", "/", StringComparison.Ordinal);

    // `created.get(ref, {})`: the record of a key, an empty dict when there is none; the plan's keys are strings.
    private static PyDict Record(PyDict created, PyValue key) =>
        PlanRules.Dict(key is PyStr s ? created.Get(s.Value) ?? new PyDict() : new PyDict());

    /// <summary><c>item_id</c>: an existing work item id as it is, a key of the plan by the id it was created with (or <c>None</c>).</summary>
    private static PyValue ItemId(PyValue reference, PyDict created) =>
        Py.IsInt(reference) ? reference : Record(created, reference).Get("id") ?? PyValue.None;

    // `json.loads(out.stdout)["id"]`: a dict without "id" is a KeyError, which create reports for the item; anything else
    // but a dict is a TypeError, on which the script stops.
    private static PyValue CreatedId(PyValue answer) => answer switch
    {
        PyDict d => d["id"],
        PyStr => throw new PyShapeException("string indices must be integers, not 'str'"),
        PyList => throw new PyShapeException("list indices must be integers or slices, not str"),
        _ => throw new PyShapeException($"'{Py.TypeName(answer)}' object is not subscriptable"),
    };

    /// <summary>
    /// <c>create</c>: at most <paramref name="batch"/> new items per call (and links, once every item exists);
    /// <paramref name="dryRun"/> prints the <c>az</c> commands and creates nothing.
    /// </summary>
    public async Task<PyDict> CreateAsync(string document, int batch, bool dryRun, CancellationToken cancellationToken = default)
    {
        var folder = await WorkFolderAsync(document, cancellationToken).ConfigureAwait(false);
        var targetFile = Path.Combine(folder, "target.json");
        var planFile = Path.Combine(folder, "plan.json");
        var tgt = LoadJson(targetFile, "run `target` first");
        var plan = LoadJson(planFile, "no plan to create");
        var checkedFile = Path.Combine(folder, "checked.json");
        var stamp = File.Exists(checkedFile) ? PyJsonReader.Loads(PyFile.Read(checkedFile)) : new PyDict();
        // Only the plan the user saw in proposal.md is created: a plan or a target changed since the last clean check is
        // refused, exit 1 as the script's FactoryError (ticket 41, Decided; SKILL.md routes on it).
        if (!(PlanRules.Dict(stamp).Get("fingerprint") is PyStr { Value: var recorded } && recorded == Fingerprint(planFile, targetFile)))
            throw new WorkItemsException("plan.json changed since its last clean check: run `check` and show the proposal " +
                                         "to the user again before creating anything");
        PlanRules.Shape shape;
        try
        {
            (_, _, shape) = PlanRules.Validate(plan, tgt, await Repo.ReadAsync(git, cancellationToken).ConfigureAwait(false));
        }
        catch (PlanRules.NoItemsException e)
        {
            throw new WorkItemsException(e.Message, PlanInvalid, new PyDict { ["errors"] = Strings([e.Message]) });
        }
        var children = shape.Children;
        var org = Py.Str(PlanRules.Index(tgt, "org"));
        var project = PlanRules.Index(tgt, "project");
        var createdFile = Path.Combine(folder, "created.json");
        var created = PlanRules.Dict(File.Exists(createdFile) ? PyJsonReader.Loads(PyFile.Read(createdFile)) : new PyDict());
        var values = Path.Combine(folder, "values");
        Directory.CreateDirectory(values);

        // Every value goes to az through a file (§9.2), written as the script writes it: str(value), in text mode.
        string ValueFile(string key, string name, PyValue value)
        {
            var path = Path.Combine(values, $"{key}.{name}.txt");
            PyFile.Write(path, Py.Str(value));
            return path;
        }

        PyValue ParentId(PyValue it)
        {
            var parent = PlanRules.Dict(it).Get("parent") ?? PyValue.None;
            return Py.IsInt(parent) || parent is PyNone ? parent : Record(created, parent).Get("id") ?? PyValue.None;
        }

        PyList CreatedNow(List<string> keys) => List(keys.Where(created.Contains).Select(k => created[k]));

        var items = PlanRules.Iterate(PlanRules.Index(plan, "items")).ToList();
        var doneNow = new List<string>();
        var commands = new PyList();
        foreach (var it in items)
        {
            var keyValue = PlanRules.Index(it, "key");
            var key = Py.Str(keyValue);
            var level = Py.Str(PlanRules.Index(it, "level"));
            var rec = created.Get(key);
            if (Py.Truthy(rec) && Py.Truthy(PlanRules.Dict(rec).Get("linked")))
                continue;
            if (doneNow.Count >= batch && !Py.Truthy(rec))
                break;
            var info = PlanRules.Index(PlanRules.Index(tgt, "levels"), level);
            var pid = ParentId(it);
            try
            {
                if (!Py.Truthy(rec))
                {
                    // Top-down: the plan lists every parent before its children (check enforces it), so the parent of a
                    // key already has its id here.
                    var planDict = PlanRules.Dict(plan);
                    var type = Py.Str(PlanRules.Index(info, "type"));
                    var titleFile = ValueFile(key, "title", PlanRules.Index(it, "title"));
                    var descriptionFile = ValueFile(key, "description", new PyStr(Proposal.WithChildren(PlanRules.Dict(it), children)));
                    var area = Py.Truthy(planDict.Get("area")) ? Py.Str(planDict["area"]) : null;
                    var iteration = Py.Truthy(planDict.Get("iteration")) ? Py.Str(planDict["iteration"]) : null;
                    // Only the fields the process has (target.json); never System.Tags, which no level maps.
                    var fields = PlanRules.Index(info, "fields");
                    var pairs = PlanRules.KeysOf(level)
                        .Where(k => PlanRules.Dict(it).Contains(k) && PlanRules.In(new PyStr(k), fields))
                        .Select(k => (Py.Str(PlanRules.Index(PlanRules.Index(fields, k), "ref")), ValueFile(key, k, PlanRules.Index(it, k))))
                        .ToList();
                    var command = AzureDevOpsHost.CreateWorkItemCommand(type, Py.Str(project), titleFile, descriptionFile, area, iteration, pairs);
                    if (dryRun)
                    {
                        var parent = PlanRules.Dict(it).Get("parent");
                        commands.Items.Add(new PyDict
                        {
                            ["key"] = keyValue,
                            ["create"] = Strings(command),
                            ["parent"] = Py.Truthy(pid) ? pid : Py.Truthy(parent) ? Str($"(id of {Py.Str(parent)})") : PyValue.None,
                        });
                        doneNow.Add(key);
                        continue;
                    }
                    var stdout = await azure.RunOnceAsync(org, command, cancellationToken).ConfigureAwait(false);
                    var wid = CreatedId(PyJsonReader.Loads(stdout.Replace("\r\n", "\n")));
                    var record = new PyDict
                    {
                        ["id"] = wid,
                        ["url"] = Str($"https://dev.azure.com/{Quote(org)}/{Quote(Py.Str(project))}/_workitems/edit/{Py.Str(wid)}"),
                        ["type"] = PlanRules.Index(info, "type"),
                        ["title"] = PlanRules.Index(it, "title"),
                        ["parent"] = pid,
                        ["linked"] = PyValue.Of(pid is PyNone),
                        ["at"] = Str(Now()),
                    };
                    rec = record;
                    created[key] = record;
                    WriteJson(createdFile, created);
                    doneNow.Add(key);
                }
                // The parent link right after the item, recorded on its own: an item created whose link failed is linked
                // on the next call, never created twice.
                if (!Py.Truthy(PlanRules.Index(rec, "linked")))
                {
                    Json(await azure.RunOnceAsync(org,
                        AzureDevOpsHost.AddRelationCommand(Py.Str(PlanRules.Index(rec, "id")), "parent", Py.Str(pid)), cancellationToken).ConfigureAwait(false));
                    PlanRules.Dict(rec)["linked"] = PyValue.Of(true);
                    WriteJson(createdFile, created);
                }
            }
            catch (Exception e) when (e is CliFailureException or ProcessStartException or PyKeyError or PyJsonDecodeException)
            {
                throw new WorkItemsException($"{key} ({Py.Str(PlanRules.Index(it, "title"))}): {e.Message}", extra: new PyDict
                {
                    ["failed"] = keyValue,
                    ["created_now"] = CreatedNow(doneNow),
                    ["note"] = Str("nothing after this item was created; run create again to resume"),
                });
            }
        }

        // Dependency links, once every item exists; each one is set on a new item, never on an existing one.
        var linksFile = Path.Combine(folder, "links.json");
        var links = PlanRules.Dict(File.Exists(linksFile) ? PyJsonReader.Loads(PyFile.Read(linksFile)) : new PyDict());
        var remaining = items.Where(it => !Py.Truthy(Record(created, PlanRules.Index(it, "key")).Get("linked")))
            .Select(it => PlanRules.Index(it, "key")).ToList();
        var linksNow = new List<string>();
        var linkCommands = new PyList();
        static string Name(PlanRules.Edge edge) => $"{Py.Str(edge.Pred)} -> {Py.Str(edge.Succ)}";
        if (dryRun || remaining.Count == 0)
        {
            foreach (var edge in shape.Edges)
            {
                var name = Name(edge);
                if (Py.Truthy(links.Get(name)))
                    continue;
                if (!dryRun && doneNow.Count + linksNow.Count >= batch)
                    break;
                var (on, relation, other) = edge.Succ is PyStr ? (edge.Succ, "predecessor", edge.Pred) : (edge.Pred, "successor", edge.Succ);
                string Id(PyValue reference) => ItemId(reference, created) is var id && Py.Truthy(id) ? Py.Str(id) : $"(id of {Py.Str(reference)})";
                var command = AzureDevOpsHost.AddRelationCommand(Id(on), relation, Id(other));
                if (dryRun)
                {
                    linkCommands.Items.Add(new PyDict { ["link"] = Str(name), ["add"] = Strings(command) });
                    continue;
                }
                string stdout;
                try
                {
                    stdout = await azure.RunOnceAsync(org, command, cancellationToken).ConfigureAwait(false);
                }
                catch (Exception e) when (e is CliFailureException or ProcessStartException)
                {
                    throw new WorkItemsException($"dependency {name}: {e.Message}", extra: new PyDict
                    {
                        ["failed"] = Str(name),
                        ["links_now"] = Strings(linksNow),
                        ["created_now"] = CreatedNow(doneNow),
                        ["note"] = Str("every item exists; run create again to add the remaining links"),
                    });
                }
                // az() of the script reads the answer: one that is not JSON stops it, as there.
                Json(stdout);
                links[name] = new PyDict
                {
                    ["predecessor"] = ItemId(edge.Pred, created), ["successor"] = ItemId(edge.Succ, created), ["at"] = Str(Now()),
                };
                WriteJson(linksFile, links);
                linksNow.Add(name);
            }
        }

        if (dryRun)
            return new PyDict
            {
                ["dry_run"] = PyValue.Of(true),
                ["would_create"] = PyValue.Of(commands.Items.Count),
                ["commands"] = commands,
                ["would_link"] = PyValue.Of(linkCommands.Items.Count),
                ["link_commands"] = linkCommands,
            };
        var linksLeft = shape.Edges.Where(e => !Py.Truthy(links.Get(Name(e)))).ToList();
        var complete = remaining.Count == 0 && linksLeft.Count == 0;
        var output = new PyDict
        {
            ["created_now"] = List(doneNow.Select(k => created[k])),
            ["created_total"] = PyValue.Of(items.Count - remaining.Count),
            ["remaining"] = PyValue.Of(remaining.Count),
            ["links_now"] = Strings(linksNow),
            ["links_remaining"] = PyValue.Of(linksLeft.Count),
            ["complete"] = PyValue.Of(complete),
            ["created_file"] = Str(PyPath.Posix(createdFile)),
        };
        if (complete)
        {
            output["tree"] = List(items.Select(it =>
            {
                var node = new PyDict { ["level"] = PlanRules.Index(it, "level") };
                foreach (var (name, value) in PlanRules.Dict(created[Py.Str(PlanRules.Index(it, "key"))]).Items)
                    node[name] = value;
                return (PyValue)node;
            }));
            output["dependencies"] = List(shape.Edges.Select(e => links[Name(e)]));
        }
        return output;
    }
}
