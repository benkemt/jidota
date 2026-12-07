using System.Collections;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Jidota.Data;
using Jidota.Hosts;
using Microsoft.Extensions.Logging;

namespace Jidota.Recording;

/// <summary>
/// Replaces every secret value of a text with <c>***</c> (ARCHITECTURE.md §9.3, Invariants 7 and 11). Every
/// write to the database (<see cref="MaskingInterceptor"/>) and every PR body (the GitHub and Azure DevOps
/// hosts) goes through it.
/// </summary>
internal interface ISecretMasker
{
    string Mask(string text);
}

/// <summary>A masker whose secret set is built again before each agent run (ticket 18): a token renewed since is masked.</summary>
internal interface IRefreshingSecretMasker : ISecretMasker
{
    Task RefreshAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// A fixed set of secret values. Its values are never exposed, logged or stored (ticket 14): only
/// <see cref="Mask"/> uses them, and <see cref="ToString"/> gives their count alone.
/// </summary>
internal sealed class SecretSet : ISecretMasker
{
    public const string Replacement = "***";

    /// <summary>No secret: for the hosts of <c>jidota init</c>, which sends no PR body and writes no row.</summary>
    public static readonly SecretSet Empty = new([]);

    private readonly Regex? _pattern;
    private readonly int _count;

    private SecretSet(IReadOnlyCollection<string> values)
    {
        _count = values.Count;
        if (values.Count == 0)
            return;

        // Longest first: an alternation takes its first matching branch, so where one secret contains
        // another, the longer one is replaced whole, not the shorter one inside it (ticket 14).
        var branches = values.OrderByDescending(v => v.Length).ThenBy(v => v, StringComparer.Ordinal).Select(Regex.Escape);
        _pattern = new Regex(string.Join('|', branches), RegexOptions.CultureInvariant);
    }

    /// <summary>The set of <paramref name="values"/>, each also in its JSON-escaped form (see <see cref="JsonEscaped"/>).</summary>
    public static SecretSet Of(IEnumerable<string> values) =>
        new(values.Where(v => v.Length > 0).SelectMany(v => new[] { v, JsonEscaped(v) }).ToHashSet(StringComparer.Ordinal));

    public string Mask(string text) => _pattern is null || text.Length == 0 ? text : _pattern.Replace(text, Replacement);

    public override string ToString() => $"{_count} secret value(s)";

    /// <summary>
    /// A value as it appears inside a JSON string: a <c>stream-json</c> line (written by Node's
    /// <c>JSON.stringify</c>) carries <c>\</c>, <c>"</c> and control characters escaped, so a password
    /// holding one of them would not match as it is. Other characters are left as they are, as
    /// <c>JSON.stringify</c> leaves them.
    /// </summary>
    internal static string JsonEscaped(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value)
        {
            builder.Append(c switch
            {
                '\\' => @"\\",
                '"' => "\\\"",
                '\n' => @"\n",
                '\r' => @"\r",
                '\t' => @"\t",
                '\b' => @"\b",
                '\f' => @"\f",
                < ' ' => $"\\u{(int)c:x4}",
                _ => c.ToString(),
            });
        }
        return builder.ToString();
    }
}

/// <summary>Where <see cref="SecretMasker"/> looks; injected so tests use their own.</summary>
internal sealed record SecretMaskerOptions
{
    public Func<IDictionary> Environment { get; init; } = System.Environment.GetEnvironmentVariables;

    /// <summary>The owner's home folder, which holds <c>.claude/.credentials.json</c>.</summary>
    public string UserProfile { get; init; } =
        System.Environment.GetFolderPath(System.Environment.SpecialFolder.UserProfile, System.Environment.SpecialFolderOption.DoNotVerify);

    /// <summary>The PostgreSQL connection of <c>config.json</c>, to mask the connection string as a whole; <c>null</c> masks the password only.</summary>
    public PostgresConnection? Postgres { get; init; }
}

/// <summary>
/// The masker of the running instance (ticket 14). Its secret set is built by <see cref="RefreshAsync"/>,
/// at the start of <c>serve</c> (ticket 32) and of each agent run (ticket 18), from:
/// <list type="table">
/// <item><term>environment variables</term><description>a name that looks like a secret
/// (<see cref="IsSecretName"/>) and a value of at least 8 characters</description></item>
/// <item><term><c>gh</c> token</term><description><c>gh auth token</c></description></item>
/// <item><term><c>az</c> tokens</term><description>the access tokens of the signed-in account</description></item>
/// <item><term><c>claude</c> token</term><description><c>CLAUDE_CODE_OAUTH_TOKEN</c>, and the tokens of
/// <c>~/.claude/.credentials.json</c> when the file exists</description></item>
/// <item><term>PostgreSQL</term><description>the password of <c>secrets.json</c> and the connection
/// string holding it</description></item>
/// </list>
/// A source that fails (CLI missing or not signed in, file absent or unreadable) is skipped, never an error.
/// </summary>
internal sealed partial class SecretMasker(
    ICliTokens tokens,
    LocalSecrets secrets,
    ILogger<SecretMasker> logger,
    SecretMaskerOptions? options = null) : IRefreshingSecretMasker
{
    /// <summary>"at least 8 characters" (§9.3): a shorter value would mask common words.</summary>
    public const int MinimumLength = 8;

    private readonly SecretMaskerOptions _options = options ?? new();
    private SecretSet? _set;

    /// <summary>
    /// Masks with the set of the last <see cref="RefreshAsync"/>. Before the first one there is no set,
    /// and masking refuses rather than letting a secret through unmasked.
    /// </summary>
    public string Mask(string text) =>
        (Volatile.Read(ref _set) ?? throw new InvalidOperationException("The secret set is not built yet: call RefreshAsync first."))
        .Mask(text);

    /// <summary>Builds the secret set again, from every source; the new set replaces the old one at once.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default) =>
        Volatile.Write(ref _set, await BuildAsync(cancellationToken).ConfigureAwait(false));

    internal async Task<SecretSet> BuildAsync(CancellationToken cancellationToken = default)
    {
        // The two CLIs are asked together: az alone takes a few seconds.
        var gitHub = Source("gh", async Task<IReadOnlyList<string>> () =>
            await tokens.GitHubTokenAsync(cancellationToken).ConfigureAwait(false) is { } token ? [token] : []);
        var azure = Source("az", () => tokens.AzureTokensAsync(cancellationToken));

        List<string> values = [.. EnvironmentValues(), .. ClaudeCredentials(), .. Postgres()];
        values.AddRange(await gitHub.ConfigureAwait(false));
        values.AddRange(await azure.ConfigureAwait(false));

        var set = SecretSet.Of(values);
        // The count only: the set itself is never logged (ticket 14).
        logger.LogDebug("Secret set built: {count}", set.ToString());
        return set;
    }

    /// <summary>
    /// A name holding <c>TOKEN</c>, <c>KEY</c>, <c>SECRET</c> or <c>PASSWORD</c>, or <c>PAT</c> as a word of
    /// its own, case ignored (§9.3). <c>PAT</c> is matched as a word, not anywhere in the name: every
    /// <c>PATH</c> variable (<c>PATH</c>, <c>PATHEXT</c>, <c>PSModulePath</c>…) holds it, and ticket 14
    /// requires <c>PATH</c> to be left alone; <c>GH_PAT</c> or <c>AZURE_DEVOPS_EXT_PAT</c> still match.
    /// </summary>
    public static bool IsSecretName(string name) =>
        SecretWords.Any(word => name.Contains(word, StringComparison.OrdinalIgnoreCase)) || PatWord().IsMatch(name);

    private static readonly string[] SecretWords = ["TOKEN", "KEY", "SECRET", "PASSWORD"];

    [GeneratedRegex("(?<![A-Za-z])PAT(?![A-Za-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PatWord();

    private IEnumerable<string> EnvironmentValues()
    {
        var values = new List<string>();
        foreach (DictionaryEntry variable in _options.Environment())
        {
            if (variable is { Key: string name, Value: string value } && IsSecretName(name) && value.Length >= MinimumLength)
                values.Add(value);
        }
        // CLAUDE_CODE_OAUTH_TOKEN already matches TOKEN; named here as the claude row of the table.
        if (_options.Environment()["CLAUDE_CODE_OAUTH_TOKEN"] is string { Length: > 0 } claude)
            values.Add(claude);
        return values;
    }

    // Every string under a key holding "token" (claudeAiOauth.accessToken, refreshToken, and those of the
    // MCP servers signed in through Claude Code). Read on any OS when the file exists.
    private IEnumerable<string> ClaudeCredentials()
    {
        var file = Path.Combine(_options.UserProfile, ".claude", ".credentials.json");
        return Skipped("claude credentials", () =>
        {
            if (!File.Exists(file))
                return [];
            using var document = JsonDocument.Parse(File.ReadAllBytes(file));
            var values = new List<string>();
            Collect(document.RootElement, values);
            return values;
        });

        static void Collect(JsonElement element, List<string> values)
        {
            if (element.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in element.EnumerateArray())
                    Collect(item, values);
                return;
            }
            if (element.ValueKind != JsonValueKind.Object)
                return;
            foreach (var property in element.EnumerateObject())
            {
                if (property.Value.ValueKind == JsonValueKind.String
                    && property.Name.Contains("token", StringComparison.OrdinalIgnoreCase)
                    && property.Value.GetString() is { Length: >= MinimumLength } token)
                    values.Add(token);
                else
                    Collect(property.Value, values);
            }
        }
    }

    private IEnumerable<string> Postgres() => Skipped("secrets.json", () =>
    {
        if (secrets.ReadPostgresPassword() is not { Length: > 0 } password)
            return [];
        return _options.Postgres is { } postgres ? [password, JidotaDatabase.ConnectionString(postgres, password)] : [password];
    });

    private IReadOnlyList<string> Skipped(string source, Func<IReadOnlyList<string>> read)
    {
        try
        {
            return read();
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // The exception type only: a parser message could quote part of the file.
            logger.LogDebug("Secret source {source} skipped: {error}", source, e.GetType().Name);
            return [];
        }
    }

    private async Task<IReadOnlyList<string>> Source(string source, Func<Task<IReadOnlyList<string>>> read)
    {
        try
        {
            return await read().ConfigureAwait(false);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            logger.LogDebug("Secret source {source} skipped: {error}", source, e.GetType().Name);
            return [];
        }
    }
}
