using System.CommandLine;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.WorkItems;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Cli;

/// <summary>
/// <c>jidota workitems target | check | create</c>: <c>workitems.py</c> of the workitems skill (tickets 40 and 41), with its
/// arguments. Runs in-process in the current directory, the owner's working copy, and needs no running instance nor
/// <c>config.json</c>; it logs nothing, as the other ported scripts. <c>workitems</c> itself is a ported command: no
/// subcommand is an argparse error, exit 2.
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
        workItems.Subcommands.Add(CreateItems(services));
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

    private static Command CreateItems(WorkItemsServices services)
    {
        var document = new Argument<string>("document");
        var batch = new Option<int>("--batch")
        {
            Description = "new items created by this call (default 10)",
            DefaultValueFactory = _ => 10,
            CustomParser = PythonInt,
        };
        var dryRun = new Option<bool>("--dry-run") { Description = "print the az commands, create nothing" };
        var create = new PortedScriptCommand("create",
            "Create the items of the plan last checked, top-down, each with its parent link, then the predecessor / successor " +
            "links, always on a new item. Refuses a plan changed since its last clean check; records each created id in " +
            "created.json and each link in links.json, stops at the first error and resumes where it stopped. Every value " +
            "goes to az through a file (@file).")
        {
            document, batch, dryRun,
        };
        // max(args.batch, 1) of the script: a batch below 1 creates one item.
        create.SetAction((parse, cancellationToken) => RunAsync(parse, services,
            script => script.CreateAsync(parse.GetValue(document)!, Math.Max(parse.GetValue(batch), 1), parse.GetValue(dryRun), cancellationToken)));
        return create;
    }

    // argparse's type=int: Python's int() of the text — blanks around it, a sign, '_' between digits; any size, so a value
    // beyond an int is held at its bound (a batch that large has no limit either way). Anything else is argparse's error.
    private static int PythonInt(System.CommandLine.Parsing.ArgumentResult result)
    {
        var text = result.Tokens.Count > 0 ? result.Tokens[^1].Value : "";
        var digits = text.Trim();
        var negative = digits.StartsWith('-');
        if (digits.Length > 0 && digits[0] is '+' or '-')
            digits = digits[1..];
        if (digits.Length == 0 || !digits.All(c => char.IsAsciiDigit(c) || c == '_') || digits[0] == '_' || digits[^1] == '_' || digits.Contains("__"))
        {
            result.AddError($"argument --batch: invalid int value: '{text}'");
            return 0;
        }
        var value = System.Numerics.BigInteger.Parse(digits.Replace("_", ""), System.Globalization.CultureInfo.InvariantCulture);
        if (negative)
            value = -value;
        return (int)System.Numerics.BigInteger.Clamp(value, int.MinValue, int.MaxValue);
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
        // The host's masker is for pull request bodies, which workitems never writes: create sends the plan the user
        // approved, as the script did.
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
