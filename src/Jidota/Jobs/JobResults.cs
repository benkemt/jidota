using System.Text.RegularExpressions;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Jobs;

/// <summary>
/// The result of a job (ARCHITECTURE.md §5 Job result, Work item; feature "Every implemented ticket keeps its result";
/// ticket 25): what it produced and how it ended, stored with the job in <c>jobs</c>, <c>pull_requests</c> and
/// <c>job_work_items</c>. Each <c>Store…</c> method writes on the caller's context, so the part of the result is
/// committed with the transition that produced it (§5 Integrity). Every row is masked before it is written
/// (<see cref="MaskingInterceptor"/>, ticket 14).
/// <list type="bullet">
/// <item>work items: at job creation (<see cref="JobCreation"/>), from the spec's <c>sources</c>;</item>
/// <item>test counts: after each build or rework (<see cref="AgentStages"/>);</item>
/// <item>review rounds: after each round (<see cref="RoundRules.StoreAsync"/>, ticket 20), and the rework count with
/// each transition to <c>rework</c> (<see cref="JidotaDatabase.TransitionAsync"/>);</item>
/// <item>approver decision: after approve (<see cref="AgentStages"/>);</item>
/// <item>diff and commits: at each delivery (<see cref="PullRequestDelivery"/>);</item>
/// <item>outcome and reason: at each final transition (<see cref="JidotaDatabase.TransitionAsync"/>);</item>
/// <item>PR state and merge commit: when the poller finds the PR merged or closed (ticket 27).</item>
/// </list>
/// A part that does not exist (no Test counts table, no PR, no decision) stays absent: never an error.
/// </summary>
internal static partial class JobResults
{
    // --- work items --------------------------------------------------------------------------------

    /// <summary>
    /// The work items a job implements: every <c>(scope)</c> line of its spec's <c>sources</c> that names an ADO work item
    /// or a GitHub issue (ticket 05), once each; none of the <c>(context)</c> ones. Only the reference and the title the
    /// spec gives are kept: the work item itself is never read (§1 non-goal). A spec body that does not parse as a spec
    /// gives none.
    /// </summary>
    public static IReadOnlyList<JobWorkItem> WorkItems(string jobId, string specTitle, string specBody)
    {
        if (IssueParser.Parse(specTitle, specBody) is not ParsedIssue.Spec { Value: var spec })
            return [];
        // A (scope) line naming neither an ADO work item nor a GitHub issue (a document path) is no work item.
        return [.. spec.ScopeItems
            .Where(s => s.Tracker is Tracker.AzureDevOps or Tracker.GitHub)
            .DistinctBy(s => (s.Tracker, s.Id))
            .Select(s => new JobWorkItem { JobId = jobId, Tracker = s.Tracker, ItemId = s.Id, Title = s.Title })];
    }

    // --- diff and commits --------------------------------------------------------------------------

    /// <summary>
    /// Diff, diff stat and commits of <c>factory/&lt;job-id&gt;</c> against <c>origin/&lt;start_branch&gt;</c> (ticket 08), replacing
    /// those of an earlier delivery: the job keeps what its last delivery held.
    /// </summary>
    public static async Task StoreChangesAsync(JidotaDbContext db, string jobId, JobChanges changes, CancellationToken cancellationToken = default)
    {
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        job.Diff = changes.Diff;
        job.DiffStat = changes.DiffStat;
        job.Commits = [.. changes.Commits.Select(c => new JobCommitEntry { Sha = c.Sha, Subject = c.Subject })];
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    // --- test counts -------------------------------------------------------------------------------

    // A markdown heading: its level and its text.
    [GeneratedRegex(@"^(?<level>#{1,6})\s+(?<text>.+?)\s*#*\s*$")]
    private static partial Regex Heading();

    [GeneratedRegex(@"^Round\s+(?<n>\d+)$")]
    private static partial Regex RoundHeading();

    /// <summary>
    /// The <c>Test counts</c> tables of <c>build.md</c> (builder.md): the build's (round 0) and each <c>## Round &lt;n&gt;</c>'s
    /// (round n). A rework appends its round to the file, with its Proof and Test counts again (builder.md, Rework rounds):
    /// a Test counts table belongs to the last <c>## Round &lt;n&gt;</c> heading above it, whatever the level of its own heading.
    /// Columns are found by their header (<c>Passed</c>, <c>Failed</c>, <c>Skipped</c>), rows by their first cell
    /// (<c>Before</c>, <c>After</c>); a cell that holds no whole number is absent. No table gives no counts.
    /// </summary>
    public static IReadOnlyList<TestCountsEntry> ParseTestCounts(string buildMd)
    {
        var lines = buildMd.TrimStart('﻿').Replace("\r\n", "\n").Split('\n');
        var counts = new Dictionary<int, TestCountsEntry>();
        var round = 0;
        for (var i = 0; i < lines.Length; i++)
        {
            var heading = Heading().Match(lines[i].Trim());
            if (!heading.Success)
                continue;
            var text = heading.Groups["text"].Value;
            if (heading.Groups["level"].Length == 2 && RoundHeading().Match(text) is { Success: true } r)
                round = int.Parse(r.Groups["n"].Value);
            else if (string.Equals(text, "Test counts", StringComparison.OrdinalIgnoreCase)
                     && ReadTable(lines, i + 1, round) is { } entry)
                counts[round] = entry; // a round written twice: the last table is the one that counts
        }
        return [.. counts.Values.OrderBy(c => c.Round)];
    }

    /// <summary>The table right under a Test counts heading (blank lines skipped), or <c>null</c> when there is none.</summary>
    private static TestCountsEntry? ReadTable(string[] lines, int from, int round)
    {
        var i = from;
        while (i < lines.Length && lines[i].Trim().Length == 0)
            i++;
        if (i >= lines.Length || !lines[i].TrimStart().StartsWith('|'))
            return null;

        var header = Cells(lines[i]);
        int Column(string name) => header.FindIndex(h => string.Equals(h, name, StringComparison.OrdinalIgnoreCase));
        var (passed, failed, skipped) = (Column("Passed"), Column("Failed"), Column("Skipped"));

        var entry = new TestCountsEntry { Round = round };
        for (i++; i < lines.Length && lines[i].TrimStart().StartsWith('|'); i++)
        {
            var cells = Cells(lines[i]);
            int? At(int column) => column >= 0 && column < cells.Count && int.TryParse(cells[column], out var n) ? n : null;
            if (cells.Count == 0)
                continue;
            if (string.Equals(cells[0], "Before", StringComparison.OrdinalIgnoreCase))
                (entry.BeforePassed, entry.BeforeFailed, entry.BeforeSkipped) = (At(passed), At(failed), At(skipped));
            else if (string.Equals(cells[0], "After", StringComparison.OrdinalIgnoreCase))
                (entry.AfterPassed, entry.AfterFailed, entry.AfterSkipped) = (At(passed), At(failed), At(skipped));
        }
        return entry;
    }

    /// <summary>The cells of a markdown table row, trimmed; the separator row gives dashes, which no column matches.</summary>
    private static List<string> Cells(string row)
    {
        var text = row.Trim();
        if (text.StartsWith('|'))
            text = text[1..];
        if (text.EndsWith('|'))
            text = text[..^1];
        return [.. text.Split('|').Select(c => c.Trim())];
    }

    /// <summary>
    /// The test counts of <c>build.md</c> as it is now, replacing the stored ones: the file holds the build and every round
    /// so far. A <c>build.md</c> without a Test counts table stores none.
    /// </summary>
    public static async Task StoreTestCountsAsync(JidotaDbContext db, string jobId, string buildMd, CancellationToken cancellationToken = default)
    {
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        job.TestCounts = [.. ParseTestCounts(buildMd)];
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    // --- approver decision -------------------------------------------------------------------------

    /// <summary>
    /// The approver's decision: the first line of <c>decision.md</c> (<c>APPROVE</c> or <c>ESCALATE</c>, as routed) and its
    /// first reason (the first <c>- </c> line, <see cref="JobFiles.FirstReason"/>); a reason the file lacks is absent.
    /// </summary>
    public static async Task StoreDecisionAsync(JidotaDbContext db, string jobId, ApproverDecision decision, string decisionMd,
        CancellationToken cancellationToken = default)
    {
        var job = await db.Jobs.SingleAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false);
        job.Decision = decision switch
        {
            ApproverDecision.Approve => "APPROVE",
            ApproverDecision.Escalate => "ESCALATE",
            _ => throw new ArgumentOutOfRangeException(nameof(decision), decision, "only a routed decision is stored"),
        };
        job.DecisionReason = JobFiles.FirstReason(decisionMd);
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    // --- PR state and merge commit -----------------------------------------------------------------

    /// <summary>
    /// The state of a job's PR on its host (tickets 09, 10): <c>mergeCommit</c> (GitHub) or <c>lastMergeCommit</c> (ADO) once
    /// merged. The poller (ticket 27) reads it for each job at <c>pr</c>, then stores it with the transition it calls for.
    /// </summary>
    public static Task<PullRequestStatus> ReadPullRequestAsync(PullRequestRecord pullRequest, string codeRepository,
        IGitHubHost gitHub, IAzureDevOpsHost azureDevOps, CancellationToken cancellationToken = default)
    {
        var repository = RemoteRepository.Parse(codeRepository)
            ?? throw new InvalidOperationException($"Job {pullRequest.JobId}: code_repo '{codeRepository}': {RemoteRepository.UnknownHost}");
        return pullRequest.Host == PullRequestHost.GitHub
            ? gitHub.PullRequestStatusAsync($"{repository.Owner}/{repository.Name}", pullRequest.Number, cancellationToken)
            : azureDevOps.PullRequestStatusAsync(repository, pullRequest.Number, cancellationToken);
    }

    /// <summary>
    /// Stores the state of the PR at <paramref name="url"/> and its merge commit; a PR that is not merged has none. Saved
    /// with the caller's unit of work: a merged PR is committed with the transition to done, which the Status Done
    /// requires (Invariant 1, ticket 21).
    /// </summary>
    public static async Task StorePullRequestAsync(JidotaDbContext db, string url, PullRequestStatus status, CancellationToken cancellationToken = default)
    {
        var row = await db.PullRequests.SingleAsync(p => p.Url == url, cancellationToken).ConfigureAwait(false);
        row.State = status.State;
        row.MergeCommit = status.State == PullRequestState.Merged ? status.MergeCommit : null;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
