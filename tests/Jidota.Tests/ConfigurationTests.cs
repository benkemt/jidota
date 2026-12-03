using System.Text.Json;
using Jidota.Data;

namespace Jidota.Tests;

// Ticket 04: <data>/jidota/, config.json, secrets.json, api.token.
[Trait("Category", "Unit")]
public sealed class ConfigurationTests : IDisposable
{
    private readonly string _data = Path.Combine(Path.GetTempPath(), "jidota-data-" + Guid.NewGuid().ToString("N"));
    private readonly JidotaPaths _paths;

    public ConfigurationTests() => _paths = new JidotaPaths(_data);

    public void Dispose()
    {
        if (Directory.Exists(_data))
            Directory.Delete(_data, recursive: true);
    }

    private static readonly PostgresConnection Postgres = new() { Host = "127.0.0.1", Port = 5433, Database = "jidota", User = "jidota" };

    [Fact]
    public void Paths_are_under_the_jidota_folder_of_the_data_folder()
    {
        Assert.Equal(Path.Combine(_data, "jidota"), _paths.Root);
        Assert.Equal(Path.Combine(_data, "jidota", "config.json"), _paths.ConfigFile);
        Assert.Equal(Path.Combine(_data, "jidota", "secrets.json"), _paths.SecretsFile);
        Assert.Equal(Path.Combine(_data, "jidota", "api.token"), _paths.ApiTokenFile);
        Assert.Equal(Path.Combine(_data, "jidota", "logs"), _paths.LogsFolder);
        Assert.Equal(Path.Combine(_data, "jidota", "clones"), _paths.DefaultClonesFolder);
    }

    [Fact]
    public void Default_paths_use_LocalApplicationData()
    {
        Assert.Equal(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), JidotaPaths.Default.DataFolder);
    }

    [Fact]
    public void Config_round_trips_with_every_field()
    {
        var written = new JidotaConfig
        {
            Project = "benkemt/2",
            IssuesRepository = "benkemt/specs",
            PollIntervalMinutes = 10,
            ParallelJobs = 2,
            Reviewers = ["security"],
            MaxReworkRounds = 1,
            RunDurationMinutes = 30,
            RunBudgetUsd = 2.5m,
            ClonesFolder = Path.Combine(_data, "elsewhere"),
            Postgres = Postgres,
            ApiPort = 9000,
            QuotaWarningThreshold = 0.8,
        };

        written.Save(_paths);
        var read = JidotaConfig.Load(_paths);

        Assert.Equal(written with { Reviewers = read.Reviewers }, read);
        Assert.Equal(["security"], read.Reviewers);
    }

    [Fact]
    public void Config_json_holds_only_the_stored_fields()
    {
        new JidotaConfig { Project = "benkemt/2", IssuesRepository = "benkemt/specs", Postgres = Postgres }.Save(_paths);

        using var document = JsonDocument.Parse(File.ReadAllText(_paths.ConfigFile));

        Assert.Equal(
            ["project", "issuesRepository", "pollIntervalMinutes", "parallelJobs", "reviewers", "maxReworkRounds",
             "runDurationMinutes", "runBudgetUsd", "postgres", "apiPort"],
            document.RootElement.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Defaults_apply_to_the_fields_that_are_absent()
    {
        Directory.CreateDirectory(_paths.Root);
        File.WriteAllText(_paths.ConfigFile, """
            {
              "project": "benkemt/2",
              "issuesRepository": "benkemt/specs",
              "postgres": { "host": "127.0.0.1", "port": 5433, "database": "jidota", "user": "jidota" }
            }
            """);

        var config = JidotaConfig.Load(_paths);

        Assert.Equal(TimeSpan.FromMinutes(5), config.PollInterval);
        Assert.Equal(3, config.ParallelJobs);
        Assert.Equal(["security", "code"], config.Reviewers);
        Assert.Equal(2, config.MaxReworkRounds);
        Assert.Equal(TimeSpan.FromMinutes(60), config.RunDuration);
        Assert.Equal(10m, config.RunBudgetUsd);
        Assert.Equal(_paths.DefaultClonesFolder, config.ClonesFolder);
        Assert.Equal(7341, config.ApiPort);
        Assert.Null(config.QuotaWarningThreshold);
        Assert.Equal(Postgres, config.Postgres);
    }

    [Fact]
    public void A_missing_config_fails_with_a_message_naming_jidota_init()
    {
        var error = Assert.Throws<ConfigurationException>(() => JidotaConfig.Load(_paths));

        Assert.Contains("jidota init", error.Message);
    }

    [Fact]
    public void A_config_missing_a_field_set_by_init_fails_with_a_message_naming_jidota_init()
    {
        Directory.CreateDirectory(_paths.Root);
        File.WriteAllText(_paths.ConfigFile, """{ "project": "benkemt/2" }""");

        var error = Assert.Throws<ConfigurationException>(() => JidotaConfig.Load(_paths));

        Assert.Contains("jidota init", error.Message);
    }

    [Fact]
    public void The_password_is_never_written_to_config_json()
    {
        const string password = "pg-Secret-0f9a8b7c6d";
        new LocalSecrets(_paths).WritePostgresPassword(password);
        new JidotaConfig { Project = "benkemt/2", IssuesRepository = "benkemt/specs", Postgres = Postgres }.Save(_paths);

        var text = File.ReadAllText(_paths.ConfigFile);

        Assert.DoesNotContain(password, text);
        Assert.DoesNotContain("password", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(password, new LocalSecrets(_paths).ReadPostgresPassword());
    }

    [Fact]
    public void Absent_secrets_read_as_null()
    {
        var secrets = new LocalSecrets(_paths);

        Assert.Null(secrets.ReadPostgresPassword());
        Assert.Null(secrets.ReadApiToken());
    }

    [Fact]
    public void A_new_api_token_is_random_and_reads_back()
    {
        var secrets = new LocalSecrets(_paths);

        var first = secrets.WriteNewApiToken();
        var second = secrets.WriteNewApiToken();

        Assert.NotEqual(first, second);
        Assert.Equal(43, second.Length); // 32 bytes, base64url without padding
        Assert.Equal(second, secrets.ReadApiToken());
    }

    [SkippableFact]
    public void On_Windows_the_password_is_DPAPI_protected_and_reads_back()
    {
        Skip.IfNot(OperatingSystem.IsWindows(), "DPAPI exists on Windows only");
        const string password = "pg-Secret-0f9a8b7c6d";
        var secrets = new LocalSecrets(_paths);

        secrets.WritePostgresPassword(password);
        var bytes = File.ReadAllBytes(_paths.SecretsFile);

        Assert.DoesNotContain(password, System.Text.Encoding.UTF8.GetString(bytes));
        Assert.DoesNotContain(password, System.Text.Encoding.Unicode.GetString(bytes));
        Assert.ThrowsAny<JsonException>(() => JsonDocument.Parse(bytes)); // not the clear JSON either
        Assert.Equal(password, secrets.ReadPostgresPassword());
    }

    [SkippableFact]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")] // Skip.IfNot below is the guard
    public void On_Linux_secrets_json_and_api_token_have_mode_0600()
    {
        Skip.IfNot(OperatingSystem.IsLinux(), "file modes are checked on Linux");
        var secrets = new LocalSecrets(_paths);

        // An existing file with a wider mode is narrowed on overwrite.
        Directory.CreateDirectory(_paths.Root);
        File.WriteAllText(_paths.SecretsFile, "{}");
        File.SetUnixFileMode(_paths.SecretsFile, (UnixFileMode)0b110_100_100); // 0644
        secrets.WritePostgresPassword("pg-Secret-0f9a8b7c6d");
        secrets.WriteNewApiToken();

        const UnixFileMode ownerOnly = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Assert.Equal(ownerOnly, File.GetUnixFileMode(_paths.SecretsFile));
        Assert.Equal(ownerOnly, File.GetUnixFileMode(_paths.ApiTokenFile));
        Assert.Equal("pg-Secret-0f9a8b7c6d", secrets.ReadPostgresPassword());
    }
}
