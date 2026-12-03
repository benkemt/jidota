using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Jidota.Tests;

// Ticket 03: Serilog, compact JSON, one file per day, job / run scopes, no command output.
[Trait("Category", "Unit")]
public sealed class LoggingTests : IDisposable
{
    private readonly string _folder = Path.Combine(Path.GetTempPath(), "jidota-logs-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_folder))
            Directory.Delete(_folder, recursive: true);
    }

    // Writes through a fresh factory, then disposes it so the file is flushed and closed.
    private List<JsonElement> Write(Action<ILogger> log, LogLevel minimumLevel = LogLevel.Information)
    {
        using (var factory = JidotaLogging.CreateLoggerFactory(new LoggingOptions { Folder = _folder, MinimumLevel = minimumLevel }))
            log(factory.CreateLogger("Jidota.Tests"));

        // Serilog creates the folder and the file only when a line is written.
        if (!Directory.Exists(_folder))
            return [];
        return [.. Directory.GetFiles(_folder)
            .SelectMany(File.ReadAllLines)
            .Select(line => JsonElement.Parse(line))];
    }

    [Fact]
    public void One_json_file_of_the_day_is_written_in_the_logs_folder()
    {
        var lines = Write(logger =>
        {
            logger.LogInformation("Poll done: {seen} tickets seen", 4);
            logger.LogWarning("Ticket {ticket} ignored", "#12");
        });

        var file = Assert.Single(Directory.GetFiles(_folder));
        // Serilog rolls on the local date.
        Assert.Equal($"jidota-{DateTime.Now:yyyyMMdd}.json", Path.GetFileName(file));
        Assert.Equal(2, lines.Count);
        Assert.Equal(4, lines[0].GetProperty("seen").GetInt32());
        Assert.Equal("Warning", lines[1].GetProperty("@l").GetString());
    }

    [Fact]
    public void Lines_inside_a_job_scope_carry_job_id_and_inside_a_run_scope_also_run_id_and_session_id()
    {
        var lines = Write(logger =>
        {
            using (logger.BeginJobScope("0007-T12-add-login"))
            {
                logger.LogInformation("Transition to {stage}", "build");
                using (logger.BeginRunScope("0007-T12-add-login", 42L, "4c534857-04ea-4f31-ad24-4cbf41d8bd5a"))
                    logger.LogError("Run ended {status}", "timeout");
            }
            logger.LogInformation("Outside any job");
        });

        Assert.Equal("0007-T12-add-login", lines[0].GetProperty("job_id").GetString());
        Assert.False(lines[0].TryGetProperty("run_id", out _));

        Assert.Equal("0007-T12-add-login", lines[1].GetProperty("job_id").GetString());
        Assert.Equal(42, lines[1].GetProperty("run_id").GetInt64());
        Assert.Equal("4c534857-04ea-4f31-ad24-4cbf41d8bd5a", lines[1].GetProperty("session_id").GetString());

        Assert.False(lines[2].TryGetProperty("job_id", out _));
    }

    [Fact]
    public void A_debug_command_line_holds_its_arguments_and_not_its_output()
    {
        const string stdout = "On branch factory/0007-T12-add-login\nnothing to commit";
        var lines = Write(logger => logger.LogCommand("git", ["status", "--short"]), LogLevel.Debug);

        var line = Assert.Single(lines);
        Assert.Equal("Debug", line.GetProperty("@l").GetString());
        Assert.Equal("git", line.GetProperty("command").GetString());
        Assert.Equal(["status", "--short"], line.GetProperty("arguments").EnumerateArray().Select(a => a.GetString()));
        Assert.DoesNotContain(stdout, line.GetRawText());
        // Time, template, level, the two arguments and the logger category: no field for an output.
        Assert.Equal(["@t", "@mt", "@l", "command", "arguments", "SourceContext"], line.EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Debug_lines_are_not_written_at_the_default_level()
    {
        var lines = Write(logger => logger.LogCommand("git", ["status"]));

        Assert.Empty(lines);
    }

    [Fact]
    public void Every_daily_file_is_kept_by_default()
    {
        Assert.Null(new LoggingOptions { Folder = _folder }.RetainedFileCountLimit);
    }

    [Fact]
    public void An_untrusted_value_of_10000_characters_is_cut_to_the_configured_length()
    {
        var options = new LoggingOptions { Folder = _folder, UntrustedValueMaxLength = 120 };

        var cut = UntrustedValue.Truncate(new string('x', 10_000), options.UntrustedValueMaxLength);

        Assert.Equal(120, cut.Length);
        Assert.EndsWith(UntrustedValue.Ellipsis, cut);
    }

    [Theory]
    [InlineData(null, "")]
    [InlineData("short", "short")]
    [InlineData("exactly-10", "exactly-10")]
    [InlineData("eleven-char", "eleven-ch…")]
    public void Truncate_keeps_values_that_fit(string? value, string expected)
    {
        Assert.Equal(expected, UntrustedValue.Truncate(value, 10));
    }

    [Fact]
    public void Truncate_never_splits_a_surrogate_pair()
    {
        // "😀" is two UTF-16 chars; a cut after 4 chars would keep half of it.
        var cut = UntrustedValue.Truncate("abc😀def", 5);

        Assert.Equal("abc…", cut);
    }

    [Fact]
    public void An_untrusted_value_is_logged_truncated()
    {
        var lines = Write(logger => logger.LogWarning("Invalid ticket yaml: {value}", UntrustedValue.Truncate(new string('y', 10_000), 200)));

        Assert.Equal(200, lines.Single().GetProperty("value").GetString()!.Length);
    }
}
