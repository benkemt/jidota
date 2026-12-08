using System.CommandLine;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jidota.Cli;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Spec;

// Ticket 38. `jidota spec publish` against the outputs of publish_github.py, recorded in Fixtures/parity/publish/ (its
// README). gh is never started: a fake runner answers each call with the answer of the golden run, checks the argv and the
// body sent through --body-file, and fails the test on a call the script did not make. The script got the --repo and
// --project of cases.json; jidota gets them from the config.json of a temporary data folder.
[Trait("Category", "Unit")]
public sealed class SpecPublishTests : IDisposable
{
    private static readonly string Parity = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity", "publish");

    private static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "cases.json"))).RootElement;

    private static readonly string Repo = Cases.GetProperty("repo").GetString()!;

    private static readonly string Project = Cases.GetProperty("project").GetString()!;

    private readonly string _work = Directory.CreateTempSubdirectory("jidota-spec-publish-").FullName;

    private readonly string _data = Directory.CreateTempSubdirectory("jidota-spec-publish-data-").FullName;

    private string Folder => Path.Combine(_work, "specs", "demo");

    public SpecPublishTests() =>
        new JidotaConfig
        {
            Project = Project,
            IssuesRepository = Repo,
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
        }.Save(new JidotaPaths(_data));

    public void Dispose()
    {
        Directory.Delete(_work, recursive: true);
        Directory.Delete(_data, recursive: true);
    }

    public static TheoryData<string> CaseNames() => [.. Cases.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Same_folder_gives_the_calls_files_stdout_stderr_and_exit_code_of_the_script(string name)
    {
        var testCase = Case(name);
        Prepare(testCase);
        var golden = Golden(name);
        var gh = new RecordedGh(golden.GetProperty("calls"), NotOnPath(testCase));

        var (exit, stdout, stderr) = Publish(gh, Args(testCase));

        Assert.Equal(golden.GetProperty("exit").GetInt32(), exit);
        // print() ends a line with the OS separator; a path in an error has the OS separators (recorded with "/").
        Assert.Equal(golden.GetProperty("stdout").GetString()!.Replace("\n", Environment.NewLine), stdout);
        Assert.Equal(golden.GetProperty("stderr").GetString(), stderr.Replace(Environment.NewLine, "\n").Replace('\\', '/'));
        Assert.Empty(gh.Pending);
        Assert.Equal(GoldenFiles(name), Files());
    }

    // --- the destination -------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("specs/demo")]
    [InlineData("specs/demo", "--dry-run")]
    [InlineData("--target")]
    [InlineData("--target", "specs/demo")]
    public void Without_config_json_it_says_to_run_jidota_init_before_reading_anything(params string[] args)
    {
        File.Delete(new JidotaPaths(_data).ConfigFile);
        // A folder that would fail on its own (no scope item) if it were read: the configuration error comes first.
        Prepare(Case("no-scope"));
        var gh = new RecordedGh(JsonDocument.Parse("[]").RootElement, []);

        var (exit, stdout, stderr) = Publish(gh, args);

        Assert.Equal(1, exit);
        Assert.Equal("", stdout);
        Assert.Equal($"error: No configuration at {new JidotaPaths(_data).ConfigFile}: run `jidota init` first.{Environment.NewLine}", stderr);
        Assert.Empty(gh.Made);
        Assert.Equal(Snapshot(Path.Combine(Parity, "folders", "no-scope")), Files());
    }

    [Fact]
    public void The_destination_is_the_configuration_one()
    {
        new JidotaConfig
        {
            Project = "someone/7",
            IssuesRepository = "someone/specs",
            Postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" },
        }.Save(new JidotaPaths(_data));

        var (exit, stdout, _) = Publish(new RecordedGh(JsonDocument.Parse("[]").RootElement, []), ["--target"]);

        Assert.Equal(0, exit);
        Assert.Equal($"repo: someone/specs{Environment.NewLine}project: someone/7{Environment.NewLine}", stdout);
    }

    [Theory]
    [InlineData("--repo", "benkemt/other")]
    [InlineData("--project", "benkemt/9")]
    public void Repo_and_project_options_are_refused_with_a_message_naming_the_configuration(string option, string value)
    {
        Prepare(Case("publish"));
        var gh = new RecordedGh(JsonDocument.Parse("[]").RootElement, []);

        var (exit, stdout, stderr) = Publish(gh, ["specs/demo", option, value]);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Equal($"error: {option} is not accepted: specs are published to the issues repository and the Project of the jidota " +
                     $"configuration ({new JidotaPaths(_data).ConfigFile}); change them with `jidota init`.{Environment.NewLine}", stderr);
        Assert.Empty(gh.Made);
        Assert.Equal(Snapshot(Path.Combine(Parity, "folders", "demo")), Files());
    }

    [Fact]
    public void A_folder_published_to_another_repository_is_refused()
    {
        var testCase = Case("repo-mismatch");
        Prepare(testCase);
        var before = Files();

        var (exit, _, stderr) = Publish(new RecordedGh(JsonDocument.Parse("[]").RootElement, []), ["specs/demo"]);

        Assert.Equal(1, exit);
        Assert.Equal($"error: this folder was published to benkemt/other, not {Repo}{Environment.NewLine}", stderr);
        Assert.Equal(before, Files());
    }

    // --- the publication -------------------------------------------------------------------------------------------------

    [Fact]
    public void A_spec_and_three_tickets_give_four_issues_three_sub_issue_links_and_four_project_adds()
    {
        Prepare(Case("publish"));
        var gh = new RecordedGh(Golden("publish").GetProperty("calls"), []);

        var (exit, _, _) = Publish(gh, ["specs/demo"]);

        Assert.Equal(0, exit);
        Assert.Equal(["Spec ADO #1084, #1086 — Export orders as CSV", "CSV writer for orders", "Export endpoint", "Download button on the orders page"],
            gh.Made.Where(a => a[..2] is ["issue", "create"]).Select(a => a[5]));
        Assert.Equal(["sub_issue_id=4000000102", "sub_issue_id=4000000103", "sub_issue_id=4000000104"],
            gh.Made.Where(a => a is ["api", "-X", "POST", "repos/benkemt/demo-specs/issues/101/sub_issues", ..]).Select(a => a[5]));
        Assert.Equal(4, gh.Made.Count(a => a is ["project", "item-add", "2", "--owner", "benkemt", ..]));
        var ticket = File.ReadAllText(Path.Combine(Folder, "tickets", "T2.md"));
        Assert.Contains("parent_spec: https://github.com/benkemt/demo-specs/issues/101", ticket);
        Assert.Contains("key: \"#103\"", ticket);
    }

    [Fact]
    public void A_failure_after_ticket_2_then_a_second_run_creates_only_ticket_3()
    {
        Prepare(Case("fail-after-t2"));
        var first = new RecordedGh(Golden("fail-after-t2").GetProperty("calls"), []);
        Assert.Equal(1, Publish(first, ["specs/demo"]).Exit);
        var published = JsonNode.Parse(File.ReadAllText(Path.Combine(Folder, "published.json")))!;
        Assert.Equal(["T1", "T2"], published["tickets"]!.AsObject().Select(t => t.Key));

        var second = new RecordedGh(Golden("resume").GetProperty("calls"), []);
        var (exit, stdout, _) = Publish(second, ["specs/demo"]);

        Assert.Equal(0, exit);
        Assert.Equal(["Download button on the orders page"], second.Made.Where(a => a[..2] is ["issue", "create"]).Select(a => a[5]));
        Assert.StartsWith($"T10: https://github.com/benkemt/demo-specs/issues/104{Environment.NewLine}", stdout);
        Assert.Equal(GoldenFiles("resume"), Files());
    }

    [Fact]
    public void A_failed_sub_issue_link_is_made_again_without_creating_the_issue_again()
    {
        Prepare(Case("fail-link"));
        Assert.Equal(1, Publish(new RecordedGh(Golden("fail-link").GetProperty("calls"), []), ["specs/demo"]).Exit);

        var second = new RecordedGh(Golden("resume-link").GetProperty("calls"), []);
        Assert.Equal(0, Publish(second, ["specs/demo"]).Exit);

        Assert.Equal(["Download button on the orders page"], second.Made.Where(a => a[..2] is ["issue", "create"]).Select(a => a[5]));
        Assert.Contains(second.Made, a => a is ["api", "-X", "POST", _, "-F", "sub_issue_id=4000000103"]);
    }

    [Fact]
    public void An_issue_creation_is_made_once_while_a_project_add_is_retried()
    {
        Prepare(Case("publish"));
        var gh = new FailingGh(argv => argv[..2] is ["issue", "create"], "HTTP 502: Bad Gateway (https://api.github.com/repos/benkemt/demo-specs/issues) (HTTP 502)");

        var (exit, _, _) = Publish(gh, ["specs/demo"]);

        Assert.Equal(1, exit);
        Assert.Single(gh.Made);
        Assert.False(File.Exists(Path.Combine(Folder, "published.json")));

        Directory.Delete(Folder, recursive: true);
        Prepare(Case("publish"));
        var retried = new FailingGh(argv => argv[..2] is ["project", "item-add"], "error connecting to api.github.com", failuresLeft: 1);

        Assert.Equal(0, Publish(retried, ["specs/demo"]).Exit);
        Assert.Equal(2, retried.Made.Count(a => a[..2] is ["project", "item-add"] && a[^1].EndsWith("/101", StringComparison.Ordinal)));
    }

    [Fact]
    public void Updated_files_are_written_with_the_line_separator_of_the_os()
    {
        Prepare(Case("publish"));

        Publish(new RecordedGh(Golden("publish").GetProperty("calls"), []), ["specs/demo"]);

        foreach (var file in new[] { "spec.md", "published.json", "tickets/T1.md", "tickets/T10.md" })
        {
            var text = File.ReadAllText(Path.Combine(Folder, file));
            Assert.Equal(text.Replace("\r\n", "\n").Replace("\n", Environment.NewLine), text);
        }
    }

    [Fact]
    public void A_spec_with_no_scope_item_exits_2_without_calling_gh()
    {
        Prepare(Case("no-scope"));
        var gh = new RecordedGh(JsonDocument.Parse("[]").RootElement, []);

        var (exit, _, stderr) = Publish(gh, ["specs/demo"]);

        Assert.Equal(2, exit);
        Assert.Equal($"error: {Path.Combine("specs", "demo", "spec.md")}: no '(scope)' item in sources{Environment.NewLine}", stderr);
        Assert.Empty(gh.Made);
    }

    [Fact]
    public void No_folder_without_target_exits_2()
    {
        var (exit, stdout, stderr) = Publish(new RecordedGh(JsonDocument.Parse("[]").RootElement, []), []);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Contains("folder is required unless --target is given", stderr);
    }

    [Fact]
    public void Published_json_is_written_as_json_dumps_writes_it()
    {
        var state = new JsonObject { ["repo"] = "a/b", ["tickets"] = new JsonObject { ["T é"] = new JsonObject { ["url"] = "x—\"\\\n", ["number"] = 3L, ["linked"] = false } }, ["empty"] = new JsonArray() };

        Assert.Equal("{\n  \"repo\": \"a/b\",\n  \"tickets\": {\n    \"T \\u00e9\": {\n      \"url\": \"x\\u2014\\\"\\\\\\n\",\n      \"number\": 3,\n" +
                     "      \"linked\": false\n    }\n  },\n  \"empty\": []\n}", PyJsonText.Dumps(state));
    }

    // --- helpers ---------------------------------------------------------------------------------------------------------

    private static JsonElement Case(string name) => Cases.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    private static JsonElement Golden(string name) => JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "golden", name, "result.json"))).RootElement;

    private static string[] Args(JsonElement testCase) => [.. testCase.GetProperty("args").EnumerateArray().Select(a => a.GetString()!)];

    private static HashSet<string> NotOnPath(JsonElement testCase) =>
        testCase.TryGetProperty("notOnPath", out var names) ? [.. names.EnumerateArray().Select(n => n.GetString()!)] : [];

    // specs/demo/ as the recorder made it: a folder of folders/, or what a previous case left, plus the files of the case.
    private void Prepare(JsonElement testCase)
    {
        if (testCase.TryGetProperty("folder", out var folder))
            Copy(Path.Combine(Parity, "folders", folder.GetString()!));
        else if (testCase.TryGetProperty("from", out var from))
            Copy(Path.Combine(Parity, "golden", from.GetString()!, "files"));
        if (testCase.TryGetProperty("files", out var files))
            foreach (var file in files.EnumerateObject())
                File.WriteAllText(Path.Combine(Folder, file.Name), file.Value.GetString());
    }

    private void Copy(string source)
    {
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var target = Path.Combine(Folder, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            File.Copy(file, target);
        }
    }

    private (int Exit, string Stdout, string Stderr) Publish(IProcessRunner gh, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var services = new SpecServices(
            () => new CliRetry(gh, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) }), TimeProvider.System, _work)
        {
            Paths = () => new JidotaPaths(_data),
        };
        var root = new RootCommand { SpecCommand.Create(services) };
        var exit = JidotaCommand.Invoke(root, ["spec", "publish", .. args], new InvocationConfiguration { Output = output, Error = error });
        return (exit, output.ToString(), error.ToString());
    }

    // Every file of a folder, relative with "/", and its text with "\n" line endings (the golden files hold them so).
    private static List<KeyValuePair<string, string>> Snapshot(string folder) =>
        Directory.Exists(folder)
            ? [.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories)
                .Select(f => new KeyValuePair<string, string>(Path.GetRelativePath(folder, f).Replace('\\', '/'),
                    File.ReadAllText(f, Encoding.UTF8).Replace("\r\n", "\n")))
                .OrderBy(f => f.Key, StringComparer.Ordinal)]
            : [];

    private List<KeyValuePair<string, string>> Files() => Snapshot(Folder);

    private static List<KeyValuePair<string, string>> GoldenFiles(string name) => Snapshot(Path.Combine(Parity, "golden", name, "files"));

    private static string[] Argv(ProcessRequest request)
    {
        Assert.Equal("gh", request.FileName);
        return [.. request.Arguments];
    }

    // The gh of a golden run: each call must be the next one recorded, argv for argv and body for body.
    private sealed class RecordedGh(JsonElement calls, HashSet<string> notOnPath) : IProcessRunner
    {
        private readonly Queue<JsonElement> _calls = new(calls.EnumerateArray());

        public List<string[]> Made { get; } = [];

        public IReadOnlyCollection<JsonElement> Pending => _calls;

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            if (notOnPath.Contains(request.FileName))
                throw new ProcessStartException($"'{request.FileName}' not found on PATH");
            var argv = Argv(request);
            string? body = null;
            if (Array.IndexOf(argv, "--body-file") is var at and >= 0)
            {
                var path = argv[at + 1];
                Assert.EndsWith(".md", path, StringComparison.Ordinal);
                body = Encoding.UTF8.GetString(File.ReadAllBytes(path));
                argv[at + 1] = "<body-file>";
            }
            Made.Add(argv);
            Assert.True(_calls.Count > 0, $"unexpected call: gh {string.Join(' ', argv)}");
            var call = _calls.Dequeue();
            Assert.Equal(call.GetProperty("argv").EnumerateArray().Select(a => a.GetString()), argv);
            if (call.TryGetProperty("body", out var expected))
                // Python writes the body file with the OS line separator; so must jidota.
                Assert.Equal(expected.GetString()!.Replace("\n", Environment.NewLine), body);
            else
                Assert.Null(body);
            return Task.FromResult(new ProcessResult(call.GetProperty("exit").GetInt32(), call.GetProperty("stdout").GetString()!,
                call.GetProperty("stderr").GetString()!));
        }
    }

    // A gh that answers like GitHub, but fails the calls it is told to.
    private sealed class FailingGh(Func<string[], bool> fails, string stderr, int failuresLeft = int.MaxValue) : IProcessRunner
    {
        private int _next = 101;

        public List<string[]> Made { get; } = [];

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            var argv = Argv(request);
            Made.Add(argv);
            if (fails(argv) && failuresLeft-- > 0)
                return Task.FromResult(new ProcessResult(1, "", stderr));
            var stdout = argv switch
            {
                ["issue", "create", ..] => $"https://github.com/{Repo}/issues/{_next++}\n",
                ["api", var path, "--jq", ".id"] => $"{4000000000 + int.Parse(path.Split('/')[^1], System.Globalization.CultureInfo.InvariantCulture)}\n",
                _ => "",
            };
            return Task.FromResult(new ProcessResult(0, stdout, ""));
        }
    }
}
