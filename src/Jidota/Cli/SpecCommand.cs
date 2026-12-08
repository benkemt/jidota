using System.CommandLine;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Cli;

/// <summary>
/// A subcommand ported from a Python script of an interactive skill (ARCHITECTURE.md §6 Compatibility, Invariant 12). Its
/// script parsed its arguments with <c>argparse</c>, which exits 2 on a bad argument (missing, unknown, without its value):
/// <see cref="JidotaCommand.Invoke"/> gives that code to a parse error of such a command, where System.CommandLine gives 1.
/// </summary>
internal sealed class PortedScriptCommand(string name, string description) : Command(name, description);

/// <summary>
/// <c>jidota spec</c>: the scripts of the spec factory skill. <c>fetch</c> is <c>fetch_source.py</c> (ticket 36), <c>graph</c>
/// is <c>ticket_graph.py</c> (ticket 37); <c>publish</c> is added by ticket 38.
/// </summary>
internal static class SpecCommand
{
    /// <param name="services">What the subcommands run with; the real CLIs, clock and current directory but in tests.</param>
    public static Command Create(SpecServices? services = null)
    {
        services ??= SpecServices.Default;
        var spec = new Command("spec", "The spec factory scripts, run by the spec factory skill in the owner's working copy.");
        spec.Subcommands.Add(Fetch(services));
        spec.Subcommands.Add(Graph(services));
        return spec;
    }

    /// <summary>
    /// <c>jidota spec graph &lt;folder&gt; [--merged IDS] [--in-progress IDS] [--mermaid] [--json]</c>: the arguments of
    /// <c>ticket_graph.py</c>. Reads only the ticket files of the folder; needs no running instance nor <c>config.json</c>.
    /// </summary>
    private static Command Graph(SpecServices services)
    {
        var folder = new Argument<string>("folder") { Description = "folder of the ticket files (T<n>.md)" };
        var merged = new Option<string>("--merged")
        {
            Description = "ids fusionnés, séparés par des virgules",
            DefaultValueFactory = _ => "",
        };
        var inProgress = new Option<string>("--in-progress")
        {
            Description = "ids en cours, séparés par des virgules",
            DefaultValueFactory = _ => "",
        };
        var mermaid = new Option<bool>("--mermaid") { Description = "Mermaid diagram; merged tickets in green, frontier in yellow" };
        var json = new Option<bool>("--json") { Description = "machine output: waves, frontier.agents, frontier.humans, warnings, tickets" };
        var graph = new PortedScriptCommand("graph",
            "Build the dependency graph of the tickets from their yaml block: the waves (topological order), the frontier " +
            "(tickets whose dependencies are all merged, for sub-agents or a human) and the tickets of the frontier that change " +
            "the same file. Exit codes: 0 valid graph, 2 invalid graph (cycle, unknown reference...).")
        {
            folder, merged, inProgress, mermaid, json,
        };
        graph.SetAction(async (parse, _) =>
        {
            var (output, error) = (parse.InvocationConfiguration.Output, parse.InvocationConfiguration.Error);
            if (ReferenceEquals(output, Console.Out) || ReferenceEquals(error, Console.Error))
            {
                // The messages are French ("Frontière", "détecté"): UTF-8 on the console, as Graph/GraphNet wrote them.
                Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
                (output, error) = (Console.Out, Console.Error);
            }
            return await SpecGraph.RunAsync(parse.GetValue(folder)!, parse.GetValue(merged)!, parse.GetValue(inProgress)!,
                parse.GetValue(mermaid), parse.GetValue(json), output, error, services.WorkingDirectory).ConfigureAwait(false);
        });
        return graph;
    }

    /// <summary>
    /// <c>jidota spec fetch &lt;source&gt; [--root specs] [--force]</c>: the arguments of <c>fetch_source.py</c>. Runs in-process in
    /// the current directory and needs no running instance nor <c>config.json</c>, as the script did; it logs nothing,
    /// so that it writes nothing but <c>source.md</c>.
    /// </summary>
    private static Command Fetch(SpecServices services)
    {
        var source = new Argument<string>("source") { Description = SourceReference.Accepted };
        var root = new Option<string>("--root")
        {
            Description = "parent folder of the output (default: specs)",
            DefaultValueFactory = _ => "specs",
        };
        var force = new Option<bool>("--force") { Description = "overwrite source.md in an existing folder" };
        var fetch = new PortedScriptCommand("fetch",
            "Read a work item (ADO) or an issue (GitHub) and its direct children into specs/<slug>/source.md. Children kept: ADO " +
            "children in state \"New\", GitHub sub-issues that are open; other children and links are listed by id and title, " +
            "not read. Prints the output folder. Exit codes: 0 written, 1 tracker or CLI error, 2 bad argument, 3 folder " +
            "already exists (use --force).")
        {
            source, root, force,
        };
        fetch.SetAction((parse, cancellationToken) =>
            SpecFetch.RunAsync(parse.GetValue(source)!, parse.GetValue(root)!, parse.GetValue(force), new SourceFetcher(services.Retry()),
                services.Time, parse.InvocationConfiguration.Output, parse.InvocationConfiguration.Error, services.WorkingDirectory,
                cancellationToken));
        return fetch;
    }
}

/// <summary>The CLIs, the clock and the working directory of the <c>spec</c> subcommands.</summary>
/// <param name="WorkingDirectory">What relative paths are under; <c>null</c> is the current directory.</param>
internal sealed record SpecServices(Func<CliRetry> Retry, TimeProvider Time, string? WorkingDirectory)
{
    public static SpecServices Default { get; } = new(() =>
    {
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        return new CliRetry(runner, NullLogger<CliRetry>.Instance, new CliRetryOptions());
    }, TimeProvider.System, null);
}
