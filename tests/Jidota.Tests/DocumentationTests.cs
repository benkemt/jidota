using System.CommandLine;
using Jidota.Cli;

namespace Jidota.Tests;

// Ticket 43: the documents of the repository describe what jidota does now, so nobody follows the old Python code factory
// (its script, its board, its backlog and its dashboard served by Python).
[Trait("Category", "Unit")]
public class DocumentationTests
{
    private static readonly string Root = PluginSkillsTests.RepositoryRoot();

    private static readonly string[] OldFactoryTerms = ["factory.py", "board.json", "backlog.md", "python -m http.server"];

    [Fact]
    public void No_document_mentions_the_Python_code_factory()
    {
        // Scope decided by the owner (ticket 43): docs/features/ and tickets/ record the history of the decisions;
        // ARCHITECTURE.md says what jidota replaces and is not edited by the implementation tickets; the fixture READMEs
        // under tests/ record where the golden files come from.
        var mentions = Documents()
            .SelectMany(file => File.ReadLines(file).Select((line, index) => (file, line, number: index + 1)))
            .Where(entry => OldFactoryTerms.Any(term => entry.line.Contains(term, StringComparison.Ordinal)))
            .Select(entry => $"{Path.GetRelativePath(Root, entry.file)}:{entry.number}: {entry.line.Trim()}");
        Assert.Empty(mentions);
    }

    [Fact]
    public void Scan_reads_the_documents_it_must_check()
    {
        // Not vacuous: the READMEs the ticket rewrote and the agents are scanned; the exempted folders are not.
        var scanned = Documents().Select(file => Path.GetRelativePath(Root, file).Replace('\\', '/')).ToHashSet();
        foreach (var expected in new[] { "README.md", "Factory/README.md", "Graph/README.md", "Factory/agents/builder.md" })
            Assert.Contains(expected, scanned);
        Assert.DoesNotContain(scanned, file => file.StartsWith("tickets/", StringComparison.Ordinal) || file == "ARCHITECTURE.md");
    }

    [Theory]
    [InlineData("README.md")]
    [InlineData("Factory/README.md")]
    [InlineData("Graph/README.md")]
    public void Every_jidota_command_of_a_README_exists(string readme)
    {
        // How to verify of ticket 43: every command shown exists in `jidota --help`.
        foreach (var (written, path, options) in PluginSkillsTests.JidotaCommands(File.ReadAllText(Path.Combine(Root, readme))))
        {
            var parse = JidotaCommand.Create().Parse([.. path, "--help"]);
            Assert.True(parse.Errors.Count == 0, $"{readme}: `{written}`: {string.Join("; ", parse.Errors.Select(e => e.Message))}");
            Assert.Equal(path.Length == 0 ? "jidota" : path[^1], parse.CommandResult.Command.Name);
            var command = parse.CommandResult.Command;
            foreach (var option in options)
                Assert.True(command.Options.Any(o => o.Name == option || o.Aliases.Contains(option)),
                    $"{readme}: `{written}`: {option} is not an option of jidota {string.Join(' ', path)}");
        }
    }

    [Fact]
    public void Factory_README_documents_the_install_and_start_commands()
    {
        var commands = PluginSkillsTests.JidotaCommands(File.ReadAllText(Path.Combine(Root, "Factory", "README.md")))
            .Select(command => string.Join(' ', command.Path))
            .ToHashSet();
        foreach (var expected in new[] { "init", "start", "status", "stop" })
            Assert.Contains(expected, commands);

        var text = File.ReadAllText(Path.Combine(Root, "Factory", "README.md"));
        Assert.Contains("dotnet tool install", text);
    }

    /// <summary>Every Markdown file of the repository but the exempted ones, build outputs and git internals.</summary>
    private static IEnumerable<string> Documents()
    {
        string[] exemptFolders = ["docs/features/", "tickets/", "tests/"];
        return Directory.EnumerateFiles(Root, "*.md", SearchOption.AllDirectories)
            .Where(file =>
            {
                var relative = Path.GetRelativePath(Root, file).Replace('\\', '/');
                var segments = relative.Split('/');
                return relative != "ARCHITECTURE.md"
                       && !exemptFolders.Any(folder => relative.StartsWith(folder, StringComparison.Ordinal))
                       && !segments.Any(segment => segment is "bin" or "obj" || segment.StartsWith('.'));
            });
    }
}
