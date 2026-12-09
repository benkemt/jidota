using System.CommandLine;
using Jidota.Cli.Init;

namespace Jidota.Cli;

/// <summary>
/// The root command `jidota`. One System.CommandLine parser for jidota and all its subcommands
/// (ARCHITECTURE.md §2.2). Subcommands: <c>init</c> (ticket 13); <c>start</c>, <c>stop</c>, <c>status</c>, <c>resume</c>,
/// <c>run</c>, <c>approve</c>, <c>rework</c>, <c>cancel</c>, <c>clean</c> and the internal <c>serve</c> (ticket 32); <c>spec fetch</c>
/// (ticket 36), <c>spec graph</c> (ticket 37), <c>spec publish</c> (ticket 38), <c>pr collect | open</c> (ticket 39), <c>workitems target | check</c> (ticket 40); <c>workitems create</c> is
/// added by ticket 41.
/// </summary>
internal static class JidotaCommand
{
    public const string Description =
        "jidota: the JidoTa code factory. Runs every agent as its own claude -p process, records every run, " +
        "picks up Ready tickets from the GitHub Project and serves a local dashboard.";

    /// <param name="paths">The data folder of the commands of ticket 32; <see cref="JidotaPaths.Default"/> but in tests.</param>
    public static RootCommand Create(Func<JidotaPaths>? paths = null)
    {
        paths ??= () => JidotaPaths.Default;
        var root = new RootCommand(Description) { InitCommand.Create() };
        foreach (var command in InstanceCommands.Create(paths))
            root.Subcommands.Add(command);
        root.Subcommands.Add(CleanCommand.Create(paths));
        root.Subcommands.Add(ServeCommand.Create(paths));
        root.Subcommands.Add(SpecCommand.Create(SpecServices.Default with { Paths = paths }));
        root.Subcommands.Add(PrCommand.Create(PrServices.Default with { Paths = paths }));
        root.Subcommands.Add(WorkItemsCommand.Create());
        return root;
    }

    /// <summary>
    /// Parses and runs <paramref name="args"/>. A parse error of a <see cref="PortedScriptCommand"/> exits 2 with the error on
    /// stderr and nothing on stdout, as <c>argparse</c> does in the script it replaces (§6 Compatibility): no help, no typo
    /// suggestion, which System.CommandLine writes on stdout.
    /// </summary>
    public static int Invoke(string[] args, InvocationConfiguration? configuration = null) => Invoke(Create(), args, configuration);

    /// <inheritdoc cref="Invoke(string[], InvocationConfiguration?)"/>
    internal static int Invoke(RootCommand root, string[] args, InvocationConfiguration? configuration)
    {
        var parse = root.Parse(args);
        if (parse.Action is not System.CommandLine.Invocation.ParseErrorAction error || parse.CommandResult.Command is not PortedScriptCommand)
            return parse.Invoke(configuration);
        error.ShowHelp = false;
        error.ShowTypoCorrections = false;
        parse.Invoke(configuration);
        return 2;
    }
}
