using System.CommandLine;
using Jidota.BranchToPr;
using Jidota.Hosts;
using Jidota.Recording;
using Microsoft.Extensions.Logging.Abstractions;

namespace Jidota.Cli;

/// <summary>
/// <c>jidota pr collect | open</c>: <c>branch_to_pr.py</c> of the branch-to-pr skill (ticket 39), with its arguments. Runs
/// in-process in the current directory, the owner's working copy, and needs no running instance; it logs nothing, as the
/// other ported scripts. <c>pr</c> itself is a ported command: no subcommand is an argparse error, exit 2.
/// </summary>
internal static class PrCommand
{
    public static Command Create(PrServices? services = null)
    {
        services ??= PrServices.Default;
        var pr = new PortedScriptCommand("pr",
            "Facts and delivery of the branch-to-pr skill: a draft pull request from a source branch into a destination branch, " +
            "on GitHub or Azure DevOps Repos (found from origin). Every command prints JSON. Exit codes: 0 ok, 1 error, 2 nothing " +
            "to propose (no commit, or a merge that changes nothing).");
        pr.Subcommands.Add(Collect(services));
        pr.Subcommands.Add(Open(services));
        return pr;
    }

    private static Command Collect(PrServices services)
    {
        var source = new Argument<string>("source");
        var destination = new Argument<string>("destination");
        var collect = new PortedScriptCommand("collect",
            "The commits of the source that origin/<destination> does not have, the code factory tickets they implement (commit " +
            "subject `T<n> - <title> (<key>)`), their spec, its scope work items, the job files, and an open PR of the same two " +
            "branches. Writes context.json and a copy of each ticket and spec to .git/branch-to-pr/<source>/, out of the working tree.")
        {
            source, destination,
        };
        collect.SetAction((parse, cancellationToken) => RunAsync(parse, services, SecretSet.Empty,
            command => command.CollectAsync(parse.GetValue(source)!, parse.GetValue(destination)!, cancellationToken), cancellationToken));
        return collect;
    }

    private static Command Open(PrServices services)
    {
        var source = new Argument<string>("source");
        var destination = new Argument<string>("destination");
        var title = new Option<string>("--title") { Required = true };
        var body = new Option<string>("--body") { Required = true, Description = "markdown file holding the PR description" };
        var dryRun = new Option<bool>("--dry-run") { Description = "print the push and the gh / az command, change nothing" };
        var open = new PortedScriptCommand("open",
            "Push the source branch (never the destination, never with force) and open the draft PR, or update the title and " +
            "description of the open PR of the same two branches. On Azure DevOps, link the scope work items of context.json.")
        {
            source, destination, title, body, dryRun,
        };
        open.SetAction(async (parse, cancellationToken) =>
        {
            var dry = parse.GetValue(dryRun);
            // The description is published: masked first (Invariant 11). A dry run sends nothing, so needs no masker.
            var masker = dry ? SecretSet.Empty : await services.Masker(services.Paths(), cancellationToken).ConfigureAwait(false);
            return await RunAsync(parse, services, masker, command => command.OpenAsync(parse.GetValue(source)!, parse.GetValue(destination)!,
                parse.GetValue(title)!, parse.GetValue(body)!, dry, cancellationToken), cancellationToken).ConfigureAwait(false);
        });
        return open;
    }

    private static Task<int> RunAsync(ParseResult parse, PrServices services, ISecretMasker masker,
        Func<BranchToPr.BranchToPr, Task<System.Text.Json.Nodes.JsonObject>> command, CancellationToken cancellationToken)
    {
        var output = parse.InvocationConfiguration.Output;
        if (ReferenceEquals(output, Console.Out))
        {
            // Ticket titles, subjects and descriptions are any text: UTF-8 on the console, as the script reconfigures stdout.
            Console.OutputEncoding = new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
            output = Console.Out;
        }
        var runner = services.Runner();
        var retry = new CliRetry(runner, NullLogger<CliRetry>.Instance, services.RetryOptions);
        var paths = services.Paths();
        var branchToPr = new BranchToPr.BranchToPr(new WorkingCopyGit(runner, retry, services.WorkingDirectory ?? Environment.CurrentDirectory),
            new GitHubHost(retry, masker), new AzureDevOpsHost(retry, masker), paths, services.Sources(paths));
        return BranchToPr.BranchToPr.RunAsync(command, branchToPr, output, cancellationToken);
    }
}

/// <summary>The processes, data folder, working copy, ticket sources and masker of <c>jidota pr</c>; real ones but in tests.</summary>
/// <param name="WorkingDirectory">The working copy; <c>null</c> is the current directory.</param>
internal sealed record PrServices(Func<IProcessRunner> Runner, Func<JidotaPaths> Paths, string? WorkingDirectory)
{
    /// <summary>The jobs of the database and the issues repository of <c>config.json</c>, each skipped when missing.</summary>
    public Func<JidotaPaths, TicketSources> Sources { get; init; } = TicketSourcesFromConfig.Load;

    /// <summary>The masker of a PR description: the secret set of the machine, built once.</summary>
    public Func<JidotaPaths, CancellationToken, Task<ISecretMasker>> Masker { get; init; } = async (paths, cancellationToken) =>
    {
        var runner = new ProcessRunner(NullLogger<ProcessRunner>.Instance);
        var masker = new SecretMasker(new CliTokens(runner), new Data.LocalSecrets(paths), NullLogger<SecretMasker>.Instance);
        await masker.RefreshAsync(cancellationToken).ConfigureAwait(false);
        return masker;
    };

    public CliRetryOptions RetryOptions { get; init; } = new();

    public static PrServices Default { get; } = new(() => new ProcessRunner(NullLogger<ProcessRunner>.Instance), () => JidotaPaths.Default, null);
}
