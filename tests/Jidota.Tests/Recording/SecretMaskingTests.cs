using System.Collections;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Tests.Hosts;

namespace Jidota.Tests.Recording;

// Ticket 14. No CLI is started: gh and az answer from a fake runner; the environment, the home folder and
// the data folder are the test's own.
[Trait("Category", "Unit")]
public sealed class SecretMaskingTests : IDisposable
{
    private readonly string _home = Directory.CreateTempSubdirectory("jidota-home-").FullName;
    private readonly string _data = Directory.CreateTempSubdirectory("jidota-data-").FullName;
    private readonly FakeCli _cli = new();
    private readonly ListLogger<SecretMasker> _log = new();
    private readonly Dictionary<string, string> _environment = new()
    {
        ["PATH"] = @"C:\Windows\system32;C:\Program Files\Git\cmd",
        ["HOME"] = "/home/owner",
    };

    public SecretMaskingTests()
    {
        // Not signed in anywhere unless a test says so.
        _cli.Fail("auth token", "no oauth token found for github.com", fileName: "gh");
        _cli.Fail("account get-access-token", "ERROR: Please run 'az login' to setup account.", fileName: "az");
    }

    public void Dispose()
    {
        Directory.Delete(_home, recursive: true);
        Directory.Delete(_data, recursive: true);
    }

    private LocalSecrets Secrets => new(new JidotaPaths(_data));

    private SecretMasker Masker(PostgresConnection? postgres = null) =>
        new(new CliTokens(_cli), Secrets, _log, new SecretMaskerOptions
        {
            Environment = () => new Hashtable(_environment),
            UserProfile = _home,
            Postgres = postgres,
        });

    private async Task<SecretMasker> RefreshedAsync(PostgresConnection? postgres = null)
    {
        var masker = Masker(postgres);
        await masker.RefreshAsync();
        return masker;
    }

    [Fact]
    public async Task A_token_variable_is_masked_in_a_json_line_a_short_value_and_path_are_not()
    {
        _environment["GITHUB_TOKEN"] = "ghp_abcdefgh123";
        _environment["MY_KEY"] = "short";
        var masker = await RefreshedAsync();

        var line = """{"type":"user","message":{"content":[{"type":"tool_result","content":"GITHUB_TOKEN=ghp_abcdefgh123 MY_KEY=short PATH=C:\\Windows\\system32;C:\\Program Files\\Git\\cmd"}]}}""";

        Assert.Equal(
            """{"type":"user","message":{"content":[{"type":"tool_result","content":"GITHUB_TOKEN=*** MY_KEY=short PATH=C:\\Windows\\system32;C:\\Program Files\\Git\\cmd"}]}}""",
            masker.Mask(line));
        // The PATH value as it is, outside JSON, is not masked either.
        Assert.Equal(_environment["PATH"], masker.Mask(_environment["PATH"]));
    }

    [Theory]
    [InlineData("GITHUB_TOKEN", true)]
    [InlineData("CLAUDE_CODE_OAUTH_TOKEN", true)]
    [InlineData("OPENAI_API_KEY", true)]
    [InlineData("apikey", true)]
    [InlineData("CLIENT_SECRET", true)]
    [InlineData("PGPASSWORD", true)]
    [InlineData("AZURE_DEVOPS_EXT_PAT", true)]
    [InlineData("GH_PAT", true)]
    [InlineData("pat", true)]
    [InlineData("PATH", false)]
    [InlineData("PATHEXT", false)]
    [InlineData("PSModulePath", false)]
    [InlineData("LD_LIBRARY_PATH", false)]
    [InlineData("HOME", false)]
    public void A_name_looks_like_a_secret(string name, bool secret) => Assert.Equal(secret, SecretMasker.IsSecretName(name));

    [Fact]
    public async Task Two_secrets_where_one_contains_the_other_are_both_fully_masked()
    {
        _environment["SHORT_TOKEN"] = "abcdefgh";
        _environment["LONG_TOKEN"] = "xxabcdefghyy";
        var masker = await RefreshedAsync();

        Assert.Equal("a=*** b=*** c=***", masker.Mask("a=abcdefgh b=xxabcdefghyy c=abcdefgh"));
    }

    [Fact]
    public async Task A_connection_string_holding_the_password_is_masked()
    {
        const string password = "pg-Pa55word-from-init";
        Secrets.WritePostgresPassword(password);
        var postgres = new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" };
        var masker = await RefreshedAsync(postgres);

        // As the database code builds it: masked whole.
        Assert.Equal("connecting with ***", masker.Mask("connecting with " + JidotaDatabase.ConnectionString(postgres, password)));
        // Written any other way: the password inside it is masked.
        Assert.Equal("Server=127.0.0.1;User Id=jidota;Password=***;", masker.Mask($"Server=127.0.0.1;User Id=jidota;Password={password};"));
        Assert.Equal("postgresql://jidota:***@127.0.0.1:5433/jidota", masker.Mask($"postgresql://jidota:{password}@127.0.0.1:5433/jidota"));
    }

    [Fact]
    public async Task A_failing_gh_still_leaves_the_environment_values_masked()
    {
        _environment["GITHUB_TOKEN"] = "ghp_abcdefgh123";
        _cli.NotOnPath("az");

        var masker = await RefreshedAsync();

        Assert.Equal("token ***", masker.Mask("token ghp_abcdefgh123"));
        Assert.Contains(_cli.Calls, c => c.FileName == "gh");
    }

    [Fact]
    public async Task Every_source_of_the_table_feeds_the_set()
    {
        _environment["GITHUB_TOKEN"] = "env-github-token-1";
        _environment["CLAUDE_CODE_OAUTH_TOKEN"] = "sk-ant-oat01-env-claude";
        _cli.Answer("auth token", "gho_fromGhAuthToken123\n", fileName: "gh");
        _cli.Answer("account get-access-token --output json", """{"accessToken":"eyJ-arm-token-0001","tokenType":"Bearer"}""", fileName: "az");
        _cli.Answer($"account get-access-token --resource {CliTokens.AzureDevOpsResource}", """{"accessToken":"eyJ-ado-token-0002","tokenType":"Bearer"}""", fileName: "az");
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        File.WriteAllText(Path.Combine(_home, ".claude", ".credentials.json"), """
            {"claudeAiOauth":{"accessToken":"sk-ant-oat01-file-access","refreshToken":"sk-ant-ort01-file-refresh","expiresAt":1767225600000,"scopes":["user:inference"],"subscriptionType":"max"},
             "mcpOAuth":{"linear|1":{"serverName":"linear","accessToken":"mcp-access-token-1","refreshToken":"mcp-refresh-token-1"}}}
            """);
        Secrets.WritePostgresPassword("pg-password-of-secrets-json");
        var masker = await RefreshedAsync(new PostgresConnection { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" });

        string[] secrets =
        [
            "env-github-token-1", "sk-ant-oat01-env-claude", "gho_fromGhAuthToken123", "eyJ-arm-token-0001", "eyJ-ado-token-0002",
            "sk-ant-oat01-file-access", "sk-ant-ort01-file-refresh", "mcp-access-token-1", "mcp-refresh-token-1", "pg-password-of-secrets-json",
        ];
        Assert.All(secrets, secret => Assert.Equal("[***]", masker.Mask($"[{secret}]")));
        // What is not a token stays.
        Assert.Equal("max user:inference linear", masker.Mask("max user:inference linear"));

        string[][] expected =
        [
            ["gh", "auth", "token"],
            ["az", "account", "get-access-token", "--output", "json"],
            ["az", "account", "get-access-token", "--resource", "499b84ac-1321-427f-aa17-267ca6975798", "--output", "json"],
        ];
        Assert.Equal(expected.Select(a => string.Join(' ', a)).Order(), _cli.Calls.Select(c => string.Join(' ', [c.FileName, .. c.Arguments])).Order());
    }

    [Fact]
    public async Task Unreadable_sources_are_skipped_without_failing()
    {
        _environment["GITHUB_TOKEN"] = "ghp_abcdefgh123";
        _cli.NotOnPath("gh");
        _cli.Answer("account get-access-token", "not json", fileName: "az");
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        File.WriteAllText(Path.Combine(_home, ".claude", ".credentials.json"), "{ broken");
        Directory.CreateDirectory(Path.Combine(_data, "jidota"));
        File.WriteAllText(new JidotaPaths(_data).SecretsFile, "not a protected secrets file");

        var masker = await RefreshedAsync();

        Assert.Equal("***", masker.Mask("ghp_abcdefgh123"));
    }

    [Fact]
    public async Task A_secret_escaped_in_json_is_masked_too()
    {
        _environment["DB_PASSWORD"] = "pa\"ss\\word99";
        var masker = await RefreshedAsync();

        Assert.Equal("""{"content":"***"}""", masker.Mask("""{"content":"pa\"ss\\word99"}"""));
        Assert.Equal("plain ***", masker.Mask("plain pa\"ss\\word99"));
    }

    [Fact]
    public async Task The_secret_set_never_appears_in_a_log()
    {
        _environment["GITHUB_TOKEN"] = "ghp_abcdefgh123";
        _cli.Answer("auth token", "gho_fromGhAuthToken123\n", fileName: "gh");
        Secrets.WritePostgresPassword("pg-password-of-secrets-json");
        Directory.CreateDirectory(Path.Combine(_home, ".claude"));
        File.WriteAllText(Path.Combine(_home, ".claude", ".credentials.json"), """{"claudeAiOauth":{"accessToken":"sk-ant-oat01-file-acc""");

        var masker = Masker();
        await masker.RefreshAsync();
        var set = await masker.BuildAsync();

        Assert.NotEmpty(_log.Entries);
        string[] secrets = ["ghp_abcdefgh123", "gho_fromGhAuthToken123", "pg-password-of-secrets-json", "sk-ant-oat01-file-acc"];
        Assert.All(_log.Entries, entry => Assert.DoesNotContain(secrets, s => entry.Message.Contains(s)));
        Assert.DoesNotContain(secrets, s => set.ToString().Contains(s));
        Assert.DoesNotContain(typeof(SecretSet).GetProperties(), p => p.PropertyType != typeof(string) && typeof(IEnumerable).IsAssignableFrom(p.PropertyType));
    }

    [Fact]
    public void Masking_before_the_set_is_built_refuses_rather_than_lets_a_secret_through()
    {
        var error = Assert.Throws<InvalidOperationException>(() => Masker().Mask("anything"));

        Assert.Contains("RefreshAsync", error.Message);
    }

    [Fact]
    public async Task A_refresh_replaces_the_set()
    {
        _environment["GITHUB_TOKEN"] = "first-token-value";
        var masker = await RefreshedAsync();
        _environment["GITHUB_TOKEN"] = "second-token-value";

        await masker.RefreshAsync();

        Assert.Equal("*** first-token-value", masker.Mask("second-token-value first-token-value"));
    }
}
