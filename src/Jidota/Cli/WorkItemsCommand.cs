using System.CommandLine;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.WorkItems;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Cli;

/// <summary>
/// <c>jidota workitems target | check</c>: <c>workitems.py</c> of the workitems skill (ticket 40), with its arguments.
/// Runs in-process in the current directory, the owner's working copy, and needs no running instance nor
/// <c>config.json</c>; it logs nothing, as the other ported scripts. <c>workitems</c> itself is a ported command: no
/// subcommand is an argparse error, exit 2. <c>create</c> is ticket 41.
/// </summary>
internal static class WorkItemsCommand
{
    public static Command Create(WorkItemsServices? services = null)
    {
        services ??= WorkItemsServices.Default;
        var workItems = new PortedScriptCommand("workitems",
            "Facts and delivery of the workitems skill: a source document broken down into an Azure DevOps backlog, Epic > " +
            "Feature > User Story > Task, every item in the same fixed format. Every command prints JSON. Exit codes: 0 ok, " +
            "1 error, 3 the plan breaks a rule.");
        workItems.Subcommands.Add(Target(services));
        workItems.Subcommands.Add(Check(services));
        return workItems;
    }

    private static Command Target(WorkItemsServices services)
    {
        var document = new Argument<string>("document");
        var org = new Option<string>("--org");
        var project = new Option<string>("--project");
        var target = new PortedScriptCommand("target",
            "The Azure DevOps organization and project (arguments, else the origin remote), the process and its work item " +
            "types, the fields of each type with their allowed values, the area and iteration paths, and the recent backlog " +
            "items. Writes target.json to .git/workitems/<document>/, out of the working tree.")
        {
            document, org, project,
        };
        target.SetAction((parse, cancellationToken) => RunAsync(parse, services,
            script => script.TargetAsync(parse.GetValue(document)!, parse.GetValue(org), parse.GetValue(project), cancellationToken)));
        return target;
    }

    private static Command Check(WorkItemsServices services)
    {
        var document = new Argument<string>("document");
        var sample = new Option<string>("--sample") { Description = "key of the item shown in full in proposal.md (default: the first story)" };
        var check = new PortedScriptCommand("check",
            "Validate plan.json against the rules of the skill and the process — hierarchy, titles, description skeletons, " +
            "acceptance criteria, story points, priority derivation, risk, no tags, predecessor / successor links, every " +
            "file:line against the repository — then write proposal.md and record the fingerprint of the plan validated.")
        {
            document, sample,
        };
        check.SetAction((parse, cancellationToken) => RunAsync(parse, services,
            script => script.CheckAsync(parse.GetValue(document)!, parse.GetValue(sample), cancellationToken)));
        return check;
    }

    private static Task<int> RunAsync(ParseResult parse, WorkItemsServices services, Func<WorkItemsScript, Task<PyDict>> command)
    {
        var output = parse.InvocationConfiguration.Output;
        if (ReferenceEquals(output, Console.Out))
        {
            // Titles and descriptions are any text: UTF-8 on the console, as the script reconfigures stdout.
            Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            output = Console.Out;
        }
        var runner = services.Runner();
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, services.RetryOptions);
        // Nothing is published: the az calls only read, so the host needs no masker.
        var script = new WorkItemsScript(new WorkingCopyGit(runner, retry, services.WorkingDirectory ?? Environment.CurrentDirectory),
            new AzureDevOpsHost(retry, SecretSet.Empty), services.Time);
        return WorkItemsScript.RunAsync(command, script, output);
    }
}

/// <summary>The processes, working copy and clock of <c>jidota workitems</c>; real ones but in tests.</summary>
/// <param name="WorkingDirectory">The working copy; <c>null</c> is the current directory.</param>
internal sealed record WorkItemsServices(Func<IProcessRunner> Runner, string? WorkingDirectory, TimeProvider Time)
{
    public CliRetryOptions RetryOptions { get; init; } = new();

    public static WorkItemsServices Default { get; } = new(() => new ProcessRunner(NullLogger<ProcessRunner>.Instance), null, TimeProvider.System);
}
