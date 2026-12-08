using System.CommandLine;
using System.Text;
using System.Text.Json;
using Jidota.Cli;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Tests.Spec;

// Ticket 36. `jidota spec fetch` against the outputs of fetch_source.py, recorded in Fixtures/parity/fetch/ (its README).
// az and gh are never started: a fake runner answers each call with the recorded answer of cases.json, and fails the test
// on a call the script did not make.
[Trait("Category", "Unit")]
public sealed class SpecFetchTests : IDisposable
{
    private static readonly string Parity = Path.Combine(AppContext.BaseDirectory, "Fixtures", "parity", "fetch");

    private static readonly JsonElement Cases = JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "cases.json"))).RootElement;

    private static readonly TimeProvider Now = new FixedTime(DateTimeOffset.Parse(Cases.GetProperty("now").GetString()!,
        System.Globalization.CultureInfo.InvariantCulture));

    private readonly string _work = Directory.CreateTempSubdirectory("jidota-spec-fetch-").FullName;

    public void Dispose() => Directory.Delete(_work, recursive: true);

    public static TheoryData<string> CaseNames() => [.. Cases.GetProperty("cases").EnumerateArray().Select(c => c.GetProperty("name").GetString()!)];

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void Same_arguments_give_the_source_md_stdout_stderr_and_exit_code_of_the_script(string name)
    {
        var testCase = Cases.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);
        var files = testCase.TryGetProperty("files", out var given)
            ? given.EnumerateObject().ToDictionary(f => f.Name, f => f.Value.GetString()!)
            : [];
        foreach (var (file, text) in files)
            Write(file, text);
        var cli = new RecordedCli(testCase);
        var golden = JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "golden", name, "result.json"))).RootElement;

        var (exit, stdout, stderr) = Fetch(cli, [.. testCase.GetProperty("args").EnumerateArray().Select(a => a.GetString()!)]);

        Assert.Equal(golden.GetProperty("exit").GetInt32(), exit);
        // print() ends a line with the OS separator; a path in an error has the OS separators (recorded with "/").
        Assert.Equal(golden.GetProperty("stdout").GetString()!.Replace("\n", Environment.NewLine), stdout);
        Assert.Equal(golden.GetProperty("stderr").GetString(), stderr.Replace(Environment.NewLine, "\n").Replace('\\', '/'));
        Assert.Empty(cli.Pending);

        var sourceMd = Path.Combine(Parity, "golden", name, "source.md");
        if (File.Exists(sourceMd))
        {
            // The golden file holds the text; Python writes it with the OS line separator, so must jidota.
            var expected = Encoding.UTF8.GetBytes(File.ReadAllText(sourceMd, Encoding.UTF8).Replace("\n", Environment.NewLine));
            Assert.Equal(expected, File.ReadAllBytes(Path.Combine(_work, stdout.Trim(), "source.md")));
        }
        else
            Assert.Equal(files.OrderBy(f => f.Key), Files());
    }

    [Fact]
    public void An_ado_feature_reads_its_new_children_only_and_lists_the_others()
    {
        var cli = new RecordedCli(Case("ado-url-feature"));

        var (exit, stdout, _) = Fetch(cli, ["https://dev.azure.com/demo-org/Demo%20Project/_workitems/edit/1084"]);

        Assert.Equal(0, exit);
        // 1085 (New) is read, comments included; 1086 (Active), the parent and the related item are shown, never read
        // further; 1085's own child 1087 is not even shown: only direct children.
        string[] shows = [.. cli.Made.Where(a => a[1] == "boards").Select(a => a[5])];
        Assert.Equal(["1084", "1085", "1086", "1000", "1090"], shows);
        Assert.Equal(["1084", "1085"], cli.Made.Where(a => a[1] == "devops").Select(a => a[9]["workItemId=".Length..]));
        var text = File.ReadAllText(Path.Combine(_work, stdout.Trim(), "source.md"));
        Assert.Contains("| ADO #1085 | child | User Story | New | CSV writer |", text);
        Assert.DoesNotContain("| ADO #1086 |", text);
        Assert.Contains("child ADO #1086 (User Story, Active) — Download button — not read: state is not New", text);
        Assert.DoesNotContain("1087", text);
    }

    [Fact]
    public void A_github_issue_reads_its_open_sub_issues_only()
    {
        var cli = new RecordedCli(Case("gh-url-issue"));

        var (exit, stdout, _) = Fetch(cli, ["https://github.com/benkemt/demo-app/issues/12"]);

        Assert.Equal(0, exit);
        Assert.Equal(["12", "13", "15"], cli.Made.Where(a => a[1] == "issue").Select(a => a[3]));
        var text = File.ReadAllText(Path.Combine(_work, stdout.Trim(), "source.md"));
        Assert.Contains("child GitHub #14 (closed) — Old export approach — not read: closed", text);
        Assert.DoesNotContain("## GitHub #14", text);
    }

    // --- the argument ----------------------------------------------------------------------------------------------------

    [Theory]
    [InlineData("ado#1084", true, "ado-1084", "Azure DevOps (az devops defaults)", "1084", null, null)]
    [InlineData("ADO#0042", true, "ado-42", "Azure DevOps (az devops defaults)", "42", null, null)]
    [InlineData("https://dev.azure.com/demo-org/Demo%20Project/_workitems/edit/1084", true, "ado-1084",
        "Azure DevOps demo-org", "1084", "https://dev.azure.com/demo-org", null)]
    [InlineData("https://dev.azure.com/demo-org/Demo/_workitems/edit/1084?fullScreen=true", true, "ado-1084",
        "Azure DevOps demo-org", "1084", "https://dev.azure.com/demo-org", null)]
    [InlineData("https://demo-org.visualstudio.com/Demo/_workitems/edit/77", true, "ado-77",
        "Azure DevOps demo-org", "77", "https://dev.azure.com/demo-org", null)]
    [InlineData("gh#12", false, "gh-12", "GitHub (current repository)", "12", null, null)]
    [InlineData("https://github.com/benkemt/demo-app/issues/12", false, "gh-12", "GitHub benkemt/demo-app", "12", null,
        "benkemt/demo-app")]
    [InlineData("HTTPS://GitHub.com/benkemt/demo-app/issues/12#issuecomment-1", false, "gh-12", "GitHub benkemt/demo-app", "12",
        null, "benkemt/demo-app")]
    public void Each_accepted_form_of_the_argument_is_parsed(string argument, bool ado, string slug, string origin, string number,
        string? organization, string? repository)
    {
        Assert.Equal(new SourceReference(ado ? SourceTracker.AzureDevOps : SourceTracker.GitHub, slug, origin, number, organization, repository), SourceReference.Parse(argument));
    }

    [Theory]
    [InlineData("jira#5")]
    [InlineData("ado#")]
    [InlineData("ado#12a")]
    [InlineData("#12")]
    [InlineData("https://github.com/benkemt/demo-app/pull/12")]
    [InlineData("https://dev.azure.com/demo-org/_workitems/edit/1084")]
    [InlineData("http://github.com/benkemt/demo-app/issues/12")]
    public void An_unknown_form_exits_2_without_calling_a_tracker(string argument)
    {
        var cli = new RecordedCli(Case("bad-argument"));

        var (exit, stdout, stderr) = Fetch(cli, [argument]);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Equal($"error: '{argument}' is not a supported source. Accepted: {SourceReference.Accepted}{Environment.NewLine}", stderr);
        Assert.Empty(Files());
    }

    [Fact]
    public void The_argument_is_read_without_its_surrounding_spaces()
    {
        var cli = new RecordedCli(Case("ado-short"));

        var (exit, stdout, _) = Fetch(cli, ["  ado#1090\t"]);

        Assert.Equal(0, exit);
        Assert.Equal($"specs/ado-1090{Environment.NewLine}", stdout);
    }

    [Theory]
    [InlineData]
    [InlineData("ado#1", "gh#2")]
    [InlineData("ado#1", "--bogus")]
    [InlineData("ado#1", "--root")]
    public void A_bad_argument_list_exits_2_as_argparse_does(params string[] args)
    {
        var (exit, stdout, _) = Fetch(new RecordedCli(Case("bad-argument")), args);

        Assert.Equal(2, exit);
        Assert.Equal("", stdout);
        Assert.Empty(Files());
    }

    // --- the folder ------------------------------------------------------------------------------------------------------

    [Fact]
    public void An_existing_folder_without_force_exits_3_and_changes_nothing()
    {
        Write("specs/gh-12/notes.md", "mine\n");
        var before = File.GetLastWriteTimeUtc(Path.Combine(_work, "specs", "gh-12", "notes.md"));
        var cli = new RecordedCli(Case("folder-exists"));

        var (exit, stdout, stderr) = Fetch(cli, ["gh#12"]);

        Assert.Equal(3, exit);
        Assert.Equal("", stdout);
        Assert.Equal($"error: {Path.Combine("specs", "gh-12")} already exists. Re-run with --force to overwrite source.md.{Environment.NewLine}", stderr);
        Assert.Empty(cli.Made);
        Assert.Equal([new KeyValuePair<string, string>("specs/gh-12/notes.md", "mine\n")], Files());
        Assert.Equal(before, File.GetLastWriteTimeUtc(Path.Combine(_work, "specs", "gh-12", "notes.md")));
    }

    [Fact]
    public void An_existing_empty_folder_is_written_without_force()
    {
        Directory.CreateDirectory(Path.Combine(_work, "specs", "ado-1090"));

        var (exit, _, _) = Fetch(new RecordedCli(Case("ado-short")), ["ado#1090"]);

        Assert.Equal(0, exit);
        Assert.True(File.Exists(Path.Combine(_work, "specs", "ado-1090", "source.md")));
    }

    [Fact]
    public void Force_overwrites_source_md_and_keeps_the_other_files_of_the_folder()
    {
        Write("specs/gh-30/source.md", "old\n");
        Write("specs/gh-30/answers.md", "kept\n");

        var (exit, _, _) = Fetch(new RecordedCli(Case("force")), ["https://github.com/benkemt/demo-app/issues/30", "--root", "specs", "--force"]);

        Assert.Equal(0, exit);
        Assert.Equal("kept\n", File.ReadAllText(Path.Combine(_work, "specs", "gh-30", "answers.md")));
        Assert.StartsWith("# Source bundle: GitHub #30", File.ReadAllText(Path.Combine(_work, "specs", "gh-30", "source.md")));
    }

    [Theory]
    [InlineData("specs", "specs/ado-1090")]
    [InlineData("./out/", "out/ado-1090")]
    [InlineData("out//nested/./x", "out/nested/x/ado-1090")]
    [InlineData(".", "ado-1090")]
    public void The_folder_is_printed_as_pathlib_prints_it(string root, string printed)
    {
        var (exit, stdout, _) = Fetch(new RecordedCli(Case("ado-short")), ["ado#1090", "--root", root]);

        Assert.Equal(0, exit);
        Assert.Equal(printed + Environment.NewLine, stdout);
        Assert.True(File.Exists(Path.Combine(_work, printed, "source.md")));
    }

    // --- tracker and CLI errors ------------------------------------------------------------------------------------------

    [Fact]
    public void A_cli_failure_exits_1_and_writes_nothing()
    {
        var cli = new RecordedCli(Case("cli-failure"));

        var (exit, stdout, stderr) = Fetch(cli, ["ado#4040"]);

        Assert.Equal(1, exit);
        Assert.Equal("", stdout);
        Assert.StartsWith("error: az boards work-item show --id 4040 --expand relations -o json failed: ERROR: TF401232:", stderr);
        Assert.Empty(Files());
        Assert.False(Directory.Exists(Path.Combine(_work, "specs")));
    }

    [Fact]
    public void A_cli_missing_from_path_exits_1()
    {
        var (exit, _, stderr) = Fetch(new RecordedCli(Case("not-on-path")), ["ado#1084"]);

        Assert.Equal(1, exit);
        Assert.Equal($"error: 'az' not found on PATH{Environment.NewLine}", stderr);
        Assert.Empty(Files());
    }

    [Fact]
    public void Unreadable_tracker_json_exits_1()
    {
        var cli = new RecordedCli(Case("ado-short"), stdoutOverride: "not json");

        var (exit, _, stderr) = Fetch(cli, ["ado#1090"]);

        Assert.Equal(1, exit);
        Assert.StartsWith("error: ", stderr);
        Assert.Empty(Files());
    }

    [Fact]
    public void A_failed_comments_call_is_written_in_place_of_the_comments()
    {
        var (exit, stdout, _) = Fetch(new RecordedCli(Case("ado-url-feature")), ["https://dev.azure.com/demo-org/Demo%20Project/_workitems/edit/1084"]);

        Assert.Equal(0, exit);
        Assert.Contains("(comments not read: az devops invoke --area wit --resource comments --route-parameters project=Demo Project " +
                        "workItemId=1085 --api-version 7.1-preview -o json --org https://dev.azure.com/demo-org failed: ERROR: VS800075:",
            File.ReadAllText(Path.Combine(_work, stdout.Trim(), "source.md")));
    }

    // --- to_text ---------------------------------------------------------------------------------------------------------

    public static TheoryData<string, string> ToTextPairs()
    {
        var data = new TheoryData<string, string>();
        foreach (var pair in JsonDocument.Parse(File.ReadAllText(Path.Combine(Parity, "golden", "to-text.json"))).RootElement.EnumerateArray())
            data.Add(pair[0].GetString()!, pair[1].GetString()!);
        return data;
    }

    [Theory]
    [MemberData(nameof(ToTextPairs))]
    public void Html_gives_the_text_of_the_script(string html, string text) => Assert.Equal(text, HtmlText.ToText(html));

    // --- helpers ---------------------------------------------------------------------------------------------------------

    private static JsonElement Case(string name) => Cases.GetProperty("cases").EnumerateArray().Single(c => c.GetProperty("name").GetString() == name);

    private (int Exit, string Stdout, string Stderr) Fetch(RecordedCli cli, string[] args)
    {
        var output = new StringWriter();
        var error = new StringWriter();
        var services = new SpecServices(
            () => new CliRetry(cli, NullLogger<CliRetry>.Instance, new CliRetryOptions { BaseDelay = TimeSpan.FromMilliseconds(1) }), Now, _work);
        var root = new RootCommand { SpecCommand.Create(services) };
        var exit = JidotaCommand.Invoke(root, ["spec", "fetch", .. args], new InvocationConfiguration { Output = output, Error = error });
        return (exit, output.ToString(), error.ToString());
    }

    private void Write(string relative, string text)
    {
        var path = Path.Combine(_work, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    // Every file under the work folder, relative with "/", and its text.
    private List<KeyValuePair<string, string>> Files() =>
        [.. Directory.EnumerateFiles(_work, "*", SearchOption.AllDirectories)
            .Select(f => new KeyValuePair<string, string>(Path.GetRelativePath(_work, f).Replace('\\', '/'), File.ReadAllText(f)))
            .OrderBy(f => f.Key)];

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    // The az / gh of one case of cases.json: each call must be the next one recorded, argv for argv.
    private sealed class RecordedCli(JsonElement testCase, string? stdoutOverride = null) : IProcessRunner
    {
        private readonly Queue<JsonElement> _calls = new(testCase.GetProperty("calls").EnumerateArray());

        private readonly HashSet<string> _notOnPath = testCase.TryGetProperty("notOnPath", out var names)
            ? [.. names.EnumerateArray().Select(n => n.GetString()!)]
            : [];

        public List<string[]> Made { get; } = [];

        public IReadOnlyCollection<JsonElement> Pending => _calls;

        public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
        {
            if (_notOnPath.Contains(request.FileName))
                throw new ProcessStartException($"'{request.FileName}' not found on PATH");
            string[] argv = [request.FileName, .. request.Arguments];
            Made.Add(argv);
            Assert.Equal("utf-8", request.Environment?["PYTHONIOENCODING"]);
            Assert.True(_calls.Count > 0, $"unexpected call: {string.Join(' ', argv)}");
            var call = _calls.Dequeue();
            Assert.Equal(call.GetProperty("argv").EnumerateArray().Select(a => a.GetString()), argv);
            var stdout = stdoutOverride
                         ?? (call.TryGetProperty("stdout", out var file) ? File.ReadAllText(Path.Combine(Parity, "answers", file.GetString()!))
                             : call.TryGetProperty("text", out var text) ? text.GetString()! : "");
            var exit = call.TryGetProperty("exit", out var code) ? code.GetInt32() : 0;
            var stderr = call.TryGetProperty("stderr", out var error) ? error.GetString()! : "";
            return Task.FromResult(new ProcessResult(exit, stdout, stderr));
        }
    }
}
