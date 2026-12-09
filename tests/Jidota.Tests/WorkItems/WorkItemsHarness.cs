using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Jidota.Cli;
using Jidota.Hosts;

namespace Jidota.Tests.WorkItems;

// Ticket 40. A working copy for `jidota workitems`, as Fixtures/parity/workitems/record.py builds one for workitems.py: the
// files of "repo" in <root>/work, git and az answered from cases.json and answers/ (its README), never started, the time of
// "now". Outputs are compared after the temporary folder is written "<root>", as the recorder writes it.
internal sealed partial class WorkItemsHarness : IDisposable
{
    public static readonly string Parity = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity", "workitems");

    public static readonly JsonObject Cases = JsonNode.Parse(File.ReadAllText(Path.Combine(Parity, "cases.json")))!.AsObject();

    public static readonly DateTimeOffset Now = DateTimeOffset.Parse(Cases["now"]!.GetValue<string>(), System.Globalization.CultureInfo.InvariantCulture);

    public WorkItemsHarness(JsonObject testCase, IReadOnlyDictionary<string, string>? extraFiles = null)
    {
        Root = Path.GetFullPath(Directory.CreateTempSubdirectory("jidota-workitems-").FullName);
        Work = Path.Combine(Root, "work");
        foreach (var (name, text) in Cases["repo"]!.AsObject().Select(f => (f.Key, f.Value!.GetValue<string>())).Concat(
                     (extraFiles ?? new Dictionary<string, string>()).Select(f => (f.Key, f.Value))))
        {
            var path = Path.Combine(Work, name);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllBytes(path, Encoding.UTF8.GetBytes(text));
        }
        Cli = new AnsweringCli(testCase, Root);
    }

    public string Root { get; }

    public string Work { get; }

    public AnsweringCli Cli { get; }

    public void Dispose() => Directory.Delete(Root, recursive: true);

    /// <summary>The work folder of AUDIT.md: in the git directory, or <c>.workitems/</c> outside git.</summary>
    public string Folder(bool inGit = true) => Path.Combine(Work, inGit ? Path.Combine(".git", "workitems") : ".workitems", "audit");

    public (int Exit, string Stdout) Run(params string[] args)
    {
        var output = new StringWriter();
        var services = new WorkItemsServices(() => Cli, Work, new FixedTime(Now))
        {
            RetryOptions = new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) },
        };
        var root = new RootCommand { WorkItemsCommand.Create(services) };
        var exit = JidotaCommand.Invoke(root, ["workitems", .. args], new InvocationConfiguration { Output = output, Error = new StringWriter() });
        return (exit, output.ToString());
    }

    [GeneratedRegex("""<root>[^\s"]*""")]
    private static partial Regex UnderRoot();

    /// <summary>The temporary folder written <c>&lt;root&gt;</c>, a path under it with <c>/</c>, lines ended by <c>\n</c>.</summary>
    public string Normalize(string text)
    {
        text = text.Replace(Environment.NewLine, "\n");
        foreach (var form in new[] { Root.Replace('\\', '/'), JsonSerializer.Serialize(Root)[1..^1], Root })
            text = text.Replace(form, "<root>");
        return UnderRoot().Replace(text, m => m.Value.Replace(@"\\", "/").Replace('\\', '/'));
    }

    /// <summary>A text file as Python wrote it: its content with <c>\n</c>, the OS line separator undone.</summary>
    public static string? Text(string path) => File.Exists(path) ? File.ReadAllText(path, Encoding.UTF8).Replace(Environment.NewLine, "\n") : null;

    public static JsonObject Golden(string kind, string name) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(Parity, "golden", kind, name, "result.json")))!.AsObject();

    /// <summary>
    /// The az of a create case, as <c>create_answer</c> of record.py: <c>az boards work-item create</c> gives a new id per item,
    /// from <c>firstId</c> on across the steps of the case; <c>relation add</c> echoes the id; the n-th create or relation
    /// call of the step listed in its <c>fail</c> gets the exit, stderr and stdout given there.
    /// </summary>
    internal sealed class CreateFake
    {
        private int _id = Cases["create"]!["firstId"]!.GetValue<int>() - 1;
        private readonly Dictionary<string, int> _counts = [];
        private JsonArray _fail = [];

        /// <summary>The step that runs next: its failures, and the calls counted from zero.</summary>
        public void Step(JsonObject step)
        {
            _fail = step["fail"]?.AsArray() ?? [];
            _counts.Clear();
        }

        public ProcessResult? Answer(string[] argv)
        {
            string kind;
            if (argv.Length >= 4 && argv[..4].SequenceEqual(["az", "boards", "work-item", "create"]))
                kind = "create";
            else if (argv.Length >= 5 && argv[..5].SequenceEqual(["az", "boards", "work-item", "relation", "add"]))
                kind = "relation";
            else
                return null;
            var n = _counts[kind] = _counts.GetValueOrDefault(kind) + 1;
            if (_fail.FirstOrDefault(f => f!["call"]!.GetValue<string>() == kind && f["n"]!.GetValue<int>() == n) is { } fail)
                return new ProcessResult(fail["exit"]?.GetValue<int>() ?? 0, fail["stdout"]?.GetValue<string>() ?? "", fail["stderr"]?.GetValue<string>() ?? "");
            if (kind == "relation")
                return new ProcessResult(0, $"{{\n  \"id\": {JsonSerializer.Serialize(argv[Array.IndexOf(argv, "--id") + 1])}\n}}\n", "");
            _id++;
            return new ProcessResult(0, $"{{\n  \"id\": {_id},\n  \"rev\": 1\n}}\n", "");
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // git and az of one case: the answers of record.py, by argv. A call it would not answer fails the test; an executable of
    // "missing" is not on PATH. Every call made is kept, argv for argv.
    internal sealed class AnsweringCli : IProcessRunner
    {
        private readonly Dictionary<string, ProcessResult> _answers = new(StringComparer.Ordinal);
        private readonly HashSet<string> _missing;

        public AnsweringCli(JsonObject testCase, string root)
        {
            var inGit = testCase["inGit"]?.GetValue<bool>() ?? true;
            var origin = testCase["origin"]?.GetValue<string>();
            var files = Cases["repo"]!.AsObject().Select(f => f.Key).Order(StringComparer.Ordinal);
            Answer(["git", "rev-parse", "--show-toplevel"], inGit
                ? new ProcessResult(0, Path.Combine(root, "work").Replace('\\', '/') + "\n", "")
                : new ProcessResult(128, "", "fatal: not a git repository (or any of the parent directories): .git\n"));
            Answer(["git", "rev-parse", "--git-common-dir"], new ProcessResult(0, ".git\n", ""));
            Answer(["git", "remote", "get-url", "origin"], origin is null
                ? new ProcessResult(2, "", "error: No such remote 'origin'\n")
                : new ProcessResult(0, origin + "\n", ""));
            Answer(["git", "ls-files"], new ProcessResult(0, string.Concat(files.Select(f => f + "\n")), ""));
            foreach (var call in testCase["az"]?.AsArray() ?? [])
            {
                var stdout = call!["stdout"] is { } file ? File.ReadAllText(Path.Combine(Parity, "answers", file.GetValue<string>()), Encoding.UTF8) : "";
                Answer([.. call["argv"]!.AsArray().Select(a => a!.GetValue<string>())],
                    new ProcessResult(call["exit"]?.GetValue<int>() ?? 0, stdout, call["stderr"]?.GetValue<string>() ?? ""));
            }
            _missing = [.. (testCase["missing"]?.AsArray() ?? []).Select(m => m!.GetValue<string>())];
        }

        public List<string[]> Made { get; } = [];

        /// <summary>Answers a call that no answer of the case lists (the az writes of create), or <c>null</c>.</summary>
        public Func<string[], ProcessResult?>? Fallback { get; set; }

        private static string Key(IEnumerable<string> argv) => string.Join('\x1f', argv);

        public void Answer(string[] argv, ProcessResult result) => _answers[Key(argv)] = result;

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            if (_missing.Contains(request.FileName))
                throw new ProcessStartException($"'{request.FileName}' not found on PATH");
            string[] argv = [request.FileName, .. request.Arguments];
            Made.Add(argv);
            if (!_answers.TryGetValue(Key(argv), out var result))
                result = Fallback?.Invoke(argv) ?? throw new InvalidOperationException($"unexpected call: {string.Join(' ', argv)}");
            return Task.FromResult(result);
        }
    }
}
