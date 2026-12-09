using System.CommandLine;
using System.Text.RegularExpressions;
using Jidota.Cli;

namespace Jidota.Tests;

// Ticket 42: the interactive skills of the plugin call `jidota` instead of Python scripts, no Python is left in the plugin,
// and the code factory skill is gone now that jidota is the orchestrator. The Factory/ folder of the repository is read,
// not the plugin/ copy next to the binaries: a build copies new files there but never removes the deleted ones.
[Trait("Category", "Unit")]
public partial class PluginSkillsTests
{
    private static readonly string Factory = Path.Combine(RepositoryRoot(), "Factory");

    [Fact]
    public void No_Python_file_and_no_Python_call_is_left_in_the_plugin()
    {
        // Scope decided by the owner (ticket 42, Job to do 6): no .py file anywhere under Factory/; no `python ` or `.py`
        // in the skills or the manifest. agents/ stays unchanged and the Factory/ documents are ticket 43's.
        var pythonFiles = Directory.EnumerateFiles(Factory, "*", SearchOption.AllDirectories)
            .Where(file => PythonFileName().IsMatch(Path.GetFileName(file)));
        Assert.Empty(pythonFiles);

        var mentions = new[] { "skills", ".claude-plugin" }
            .SelectMany(folder => Directory.EnumerateFiles(Path.Combine(Factory, folder), "*", SearchOption.AllDirectories))
            .SelectMany(file => File.ReadLines(file).Select((line, index) => (file, line, number: index + 1)))
            .Where(entry => PythonMention().IsMatch(entry.line))
            .Select(entry => $"{Path.GetRelativePath(Factory, entry.file)}:{entry.number}: {entry.line.Trim()}");
        Assert.Empty(mentions);
    }

    [Fact]
    public void Code_factory_skill_is_removed_and_the_six_agents_are_kept()
    {
        Assert.False(Directory.Exists(Path.Combine(Factory, "skills", "code-factory")));

        var agents = Directory.EnumerateFiles(Path.Combine(Factory, "agents"), "*.md").Select(Path.GetFileNameWithoutExtension).Order();
        Assert.Equal(["approver", "builder", "code-reviewer", "security-reviewer", "spec-writer", "ticket-writer"], agents);
    }

    [Fact]
    public void Every_jidota_command_written_in_a_skill_parses_and_its_help_succeeds()
    {
        var commands = SkillCommands().ToList();

        // Not vacuous: every ported script the three skills used to call is now written as its subcommand.
        var paths = commands.Select(command => string.Join(' ', command.Path)).ToHashSet();
        foreach (var expected in new[]
                 {
                     "spec fetch", "spec graph", "spec publish", "pr collect", "pr open",
                     "workitems target", "workitems check", "workitems create",
                 })
            Assert.Contains(expected, paths);

        foreach (var (skill, written, path, options) in commands)
        {
            var output = new StringWriter();
            var parse = JidotaCommand.Create().Parse([.. path, "--help"]);
            Assert.True(parse.Errors.Count == 0, $"{skill}: `{written}`: {string.Join("; ", parse.Errors.Select(e => e.Message))}");
            Assert.Equal(path[^1], parse.CommandResult.Command.Name);

            var exit = parse.Invoke(new InvocationConfiguration { Output = output, Error = new StringWriter() });
            Assert.True(exit == 0, $"{skill}: `{written}`: --help exited {exit}");
            Assert.Contains("Usage:", output.ToString());

            var command = parse.CommandResult.Command;
            foreach (var option in options)
                Assert.True(command.Options.Any(o => o.Name == option || o.Aliases.Contains(option)),
                    $"{skill}: `{written}`: {option} is not an option of jidota {string.Join(' ', path)}");
        }
    }

    /// <summary>
    /// The <c>jidota …</c> commands of every <c>SKILL.md</c>: the lines of the code blocks and the inline code spans that start
    /// with <c>jidota</c>, and the spans that start with a one-letter alias the skill defines ("Below, `B` stands for:" followed
    /// by a code block holding <c>jidota pr</c>), expanded. A command's path is its leading subcommand words, up to the first
    /// placeholder or value (<c>"&lt;source&gt;"</c>, <c>specs/&lt;slug&gt;/tickets</c>); its options are the <c>--</c> tokens,
    /// optional brackets removed.
    /// </summary>
    private static IEnumerable<(string Skill, string Written, string[] Path, string[] Options)> SkillCommands()
    {
        foreach (var file in Directory.EnumerateFiles(Path.Combine(Factory, "skills"), "SKILL.md", SearchOption.AllDirectories))
        {
            var skill = Path.GetFileName(Path.GetDirectoryName(file)!);
            foreach (var (written, path, options) in JidotaCommands(File.ReadAllText(file)))
                yield return (skill, written, path, options);
        }
    }

    /// <summary>
    /// The <c>jidota …</c> commands written in one Markdown text, as <see cref="SkillCommands"/> describes them; also read by
    /// <see cref="DocumentationTests"/> for the READMEs (ticket 43).
    /// </summary>
    internal static IEnumerable<(string Written, string[] Path, string[] Options)> JidotaCommands(string text)
    {
        text = text.Replace("\r\n", "\n");
        var aliases = AliasDefinition().Matches(text).ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value.Trim());

        var written = CodeBlock().Matches(text)
            .SelectMany(block => block.Groups[1].Value.Split('\n'))
            .Concat(InlineCode().Matches(text).Select(span => span.Groups[1].Value))
            .Select(line => line.Trim())
            .Select(line => aliases.FirstOrDefault(alias => line == alias.Key || line.StartsWith(alias.Key + " ", StringComparison.Ordinal)) is { Key: not null } alias
                ? alias.Value + line[alias.Key.Length..]
                : line)
            .Where(line => line.StartsWith("jidota ", StringComparison.Ordinal))
            .Distinct();

        foreach (var line in written)
        {
            var tokens = Token().Matches(line).Select(t => t.Value.Trim('[', ']')).Where(t => t.Length > 0).Skip(1).ToArray();
            var path = tokens.TakeWhile(t => Word().IsMatch(t)).ToArray();
            var options = tokens.Where(t => t.StartsWith("--", StringComparison.Ordinal)).ToArray();
            yield return (line, path, options);
        }
    }

    internal static string RepositoryRoot()
    {
        for (var folder = new DirectoryInfo(AppContext.BaseDirectory); folder is not null; folder = folder.Parent)
            if (File.Exists(Path.Combine(folder.FullName, "jidota.slnx")))
                return folder.FullName;
        throw new InvalidOperationException($"jidota.slnx not found above {AppContext.BaseDirectory}");
    }

    [GeneratedRegex(@"\.py", RegexOptions.IgnoreCase)]
    private static partial Regex PythonFileName();

    [GeneratedRegex(@"python |\.py")]
    private static partial Regex PythonMention();

    [GeneratedRegex(@"`(\w)` stands for:\s*```[^\n]*\n([^\n]+)\n```")]
    private static partial Regex AliasDefinition();

    [GeneratedRegex(@"```[^\n]*\n(.*?)```", RegexOptions.Singleline)]
    private static partial Regex CodeBlock();

    [GeneratedRegex(@"(?<!`)`([^`\n]+)`(?!`)")]
    private static partial Regex InlineCode();

    [GeneratedRegex(@"""[^""]*""|\S+")]
    private static partial Regex Token();

    [GeneratedRegex(@"^[a-z][a-z-]*$")]
    private static partial Regex Word();
}
