using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jidota.Tests.Recording;

// The reference claude -p runs of ticket 02 (Fixtures/stream-json/README.md): they must stay
// readable line by line, and a committed fixture must never carry a secret of a machine (§9.3).
[Trait("Category", "Unit")]
public partial class StreamJsonFixturesTests
{
    private static readonly string FixtureFolder =
        Path.Combine(AppContext.BaseDirectory, "Fixtures", "stream-json");

    // rate-limit.jsonl is not listed: no allowed_warning event was seen yet (see the README).
    [Theory]
    [InlineData("finished.jsonl")]
    [InlineData("tool-error.jsonl")]
    [InlineData("permission-denied.jsonl")]
    [InlineData("resume.jsonl")]
    [InlineData("budget.jsonl")]
    [InlineData("auth.jsonl")]
    public void Fixture_exists(string file)
    {
        Assert.True(File.Exists(Path.Combine(FixtureFolder, file)), $"missing {file}");
    }

    public static TheoryData<string> Fixtures()
    {
        var data = new TheoryData<string>();
        foreach (var path in Directory.GetFiles(FixtureFolder, "*.jsonl").Order())
            data.Add(Path.GetFileName(path));
        return data;
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Every_line_parses_as_json(string file)
    {
        var lines = File.ReadAllLines(Path.Combine(FixtureFolder, file));

        Assert.NotEmpty(lines);
        for (var i = 0; i < lines.Length; i++)
        {
            var exception = Record.Exception(() => JsonDocument.Parse(lines[i]).Dispose());
            Assert.True(exception is null, $"{file} line {i + 1}: {exception?.Message}");
        }
    }

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void Fixture_holds_no_secret_user_name_or_home_path(string file)
    {
        var raw = File.ReadAllText(Path.Combine(FixtureFolder, file));
        // Paths and values appear JSON-escaped in the raw text: compare against the decoded
        // strings too.
        var decoded = DecodedStrings(raw);

        foreach (var value in ForbiddenValues())
        {
            Assert.False(raw.Contains(value, StringComparison.OrdinalIgnoreCase)
                         || decoded.Contains(value, StringComparison.OrdinalIgnoreCase),
                $"{file} holds a value that must be masked (length {value.Length})");
        }

        var token = TokenShape().Match(decoded);
        Assert.False(token.Success, $"{file} holds a token-shaped string at index {token.Index}");
    }

    // The environment rule of ticket 14 (§9.3): a variable whose name contains TOKEN, KEY,
    // SECRET, PASSWORD or PAT, with a value of at least 8 characters. Taken by plain substring,
    // which also catches PATH-like names: a wider net is safe for a "nothing leaked" check.
    // Plus the home folder and user name of the machine running the tests (ticket 02).
    private static IEnumerable<string> ForbiddenValues()
    {
        string[] secretNameParts = ["TOKEN", "KEY", "SECRET", "PASSWORD", "PAT"];
        foreach (System.Collections.DictionaryEntry variable in Environment.GetEnvironmentVariables())
        {
            var name = (string)variable.Key;
            var value = variable.Value as string ?? "";
            if (value.Length >= 8
                && secretNameParts.Any(part => name.Contains(part, StringComparison.OrdinalIgnoreCase)))
                yield return value;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (home.Length > 3)
        {
            yield return home;
            yield return home.Replace('\\', '/');
        }

        // A very short user name ("dev", "ci") would match ordinary words of the output.
        if (Environment.UserName.Length >= 5)
            yield return Environment.UserName;
    }

    private static string DecodedStrings(string raw)
    {
        var text = new StringBuilder();
        foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            using var document = JsonDocument.Parse(line);
            Collect(document.RootElement, text);
        }
        return text.ToString();
    }

    private static void Collect(JsonElement element, StringBuilder text)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    text.Append(property.Name).Append('\n');
                    Collect(property.Value, text);
                }
                break;
            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                    Collect(item, text);
                break;
            case JsonValueKind.String:
                text.Append(element.GetString()).Append('\n');
                break;
        }
    }

    // Anthropic keys and OAuth tokens, GitHub tokens, and JWTs (Azure access tokens).
    [GeneratedRegex(@"sk-ant-[A-Za-z0-9_-]{8,}|\bgh[pousr]_[A-Za-z0-9]{20,}|github_pat_[A-Za-z0-9_]{20,}|eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_-]{10,}\.")]
    private static partial Regex TokenShape();
}
