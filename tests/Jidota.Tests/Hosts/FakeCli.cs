using Jidota.Hosts;

namespace Jidota.Tests.Hosts;

// A gh or az that is never started (tickets 09, 10). Answers by the start of the argv; the last
// matching rule wins, a rule with `times` is used up. Captures the text file of `--body-file <file>`
// (gh) and `--description @<file>` (az) while it exists, since the host removes it after the call,
// and records the argv with "<file>" in its place.
internal sealed class FakeCli : IProcessRunner
{
    private readonly List<(string Prefix, ProcessResult Result, int? Times)> _rules = [];

    public List<ProcessRequest> Calls { get; } = [];

    public List<(string Path, string Content)> BodyFiles { get; } = [];

    public void Answer(string prefix, string stdout) => _rules.Add((prefix, new ProcessResult(0, stdout, ""), null));

    public void Fail(string prefix, string stderr, int? times = null) => _rules.Add((prefix, new ProcessResult(1, "", stderr), times));

    public Task<ProcessResult> RunAsync(ProcessRequest request, CancellationToken cancellationToken = default)
    {
        var arguments = request.Arguments.ToArray();
        for (var i = 0; i < arguments.Length - 1; i++)
        {
            var (path, placeholder) = arguments[i] switch
            {
                "--body-file" => (arguments[i + 1], "<file>"),
                "--description" when arguments[i + 1].StartsWith('@') => (arguments[i + 1][1..], "@<file>"),
                _ => (null, null),
            };
            if (path is null)
                continue;
            BodyFiles.Add((path, File.ReadAllText(path)));
            arguments[i + 1] = placeholder!;
        }
        Calls.Add(request with { Arguments = arguments });

        var line = string.Join(' ', request.Arguments);
        for (var i = _rules.Count - 1; i >= 0; i--)
        {
            var rule = _rules[i];
            if (!line.StartsWith(rule.Prefix, StringComparison.Ordinal))
                continue;
            if (rule.Times is { } times)
                _rules[i] = times > 1 ? rule with { Times = times - 1 } : rule with { Prefix = "\0used" };
            return Task.FromResult(rule.Result);
        }
        return Task.FromResult(new ProcessResult(0, "", ""));
    }
}
