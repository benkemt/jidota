using System.Text.RegularExpressions;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Recording;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>What the description of a job's PR is written from (ticket 24).</summary>
/// <param name="Escalated">The approver escalated: the reasons go on top.</param>
/// <param name="BuildMd">The text of <c>build.md</c>; empty when absent.</param>
/// <param name="DecisionMd">The text of <c>decision.md</c>; empty when absent.</param>
/// <param name="Rounds">The review rounds of the job, as stored.</param>
/// <param name="ScopeItems">The <c>(scope)</c> work items of the job's spec, as stored (ticket 25).</param>
internal sealed record PullRequestDescriptionInput(
    Job Job,
    HostKind Host,
    bool Escalated,
    string BuildMd,
    string DecisionMd,
    IReadOnlyList<ReviewRound> Rounds,
    IReadOnlyList<JobWorkItem> ScopeItems);

/// <summary>
/// The description of a job's draft PR (ARCHITECTURE.md §4 pr; ticket 24), as <c>pr_body</c> of <c>factory.py</c>
/// writes it, masked (ticket 14) before it is sent.
/// </summary>
internal static partial class PullRequestDescription
{
    // A "## " heading of a markdown file, as MD_SECTION of factory.py.
    [GeneratedRegex("^## (.+)$", RegexOptions.Multiline)]
    private static partial Regex Section();

    // A code span (left as it is: the host links nothing in it), or a bare #<n>: not preceded by a word
    // character, "/" (owner/repo#41, a qualified reference), "&" (an HTML entity) or "#".
    [GeneratedRegex(@"(?<code>(`+).*?\1)|(?<![\w/&#])(?<bare>#\d+)\b")]
    private static partial Regex CodeOrBareKey();

    [GeneratedRegex(@"^\s*(```|~~~)")]
    private static partial Regex Fence();

    public static string Build(PullRequestDescriptionInput input, ISecretMasker masker)
    {
        var job = input.Job;
        var output = new List<string>();
        if (input.Escalated)
            output.AddRange([$"> **Escalated: a human decides.** {job.Reason ?? "See the decision below."}", ""]);
        // No bare key here: #41 would link to an issue or work item of the code repository.
        output.AddRange(
        [
            $"- Ticket: {job.TicketId} — {job.TicketUrl}",
            $"- Spec: {job.SpecTitle} — {job.SpecUrl}",
            $"- Job: `{job.Id}`, `{job.Branch}` → `{job.StartBranch}`",
            "",
        ]);

        var sections = Sections(input.BuildMd);
        var rounds = sections.Where(s => s.Title.StartsWith("Round ", StringComparison.Ordinal)).ToList();
        if (rounds.Count > 0)
            output.AddRange([$"## Proof — {rounds[^1].Title}", "", rounds[^1].Body, ""]);
        else
        {
            if (sections.FirstOrDefault(s => s.Title == "Proof") is { Title: not null } proof)
                output.AddRange(["## Proof", "", proof.Body, ""]);
            if (sections.FirstOrDefault(s => s.Title == "Test counts") is { Title: not null } counts)
                output.AddRange(["## Test counts", "", counts.Body, ""]);
        }

        if (input.Rounds.Count > 0)
        {
            var ordered = input.Rounds.OrderBy(r => r.Number).ToList();
            var names = ordered.SelectMany(r => r.Verdicts.Select(v => v.Reviewer)).Distinct().ToList();
            output.Add("## Reviews");
            output.Add("");
            output.Add("| Round | " + string.Join(" | ", names) + " |");
            output.Add("|---|" + string.Concat(Enumerable.Repeat("---|", names.Count)));
            output.AddRange(ordered.Select(r => $"| {r.Number} | " + string.Join(" | ",
                names.Select(n => r.Verdicts.FirstOrDefault(v => v.Reviewer == n) is { } v ? Word(v.Verdict) : "—")) + " |"));
            output.Add("");
        }

        if (input.DecisionMd.Length > 0)
        {
            var lines = input.DecisionMd.TrimStart('﻿').Split('\n').Select(l => l.TrimEnd('\r')).ToList();
            var kept = lines.Skip(1).Where(l => !l.StartsWith("# ", StringComparison.Ordinal));
            output.AddRange([$"## Decision: {lines[0].Trim()}", "", string.Join('\n', kept).Trim(), ""]);
        }

        // On a GitHub host the (scope) work items are named here; on Azure DevOps they are linked to the PR.
        if (input.Host == HostKind.GitHub && input.ScopeItems.Count > 0)
        {
            output.AddRange(["## Features", ""]);
            output.AddRange(input.ScopeItems.Select(Named));
            output.Add("");
        }

        output.Add($"Draft opened by the JidoTa code factory. Job files: `jobs/{job.Id}/` in the jidota folder (not in the " +
                   "repository). Marking it ready, approving and completing it stay human.");
        var body = string.Join('\n', output).Trim() + "\n";
        // Masked before it is sent (ticket 14); then no line keeps a bare #<n>.
        return NoBareKeys(masker.Mask(body));
    }

    /// <summary>
    /// Every bare <c>#&lt;n&gt;</c> outside code becomes the code span <c>`#&lt;n&gt;`</c>: on GitHub it would link to
    /// issue n of the code repository, on Azure DevOps to work item n. Text copied from <c>build.md</c> and
    /// <c>decision.md</c> (a commit subject ends with <c>(#41)</c>) is covered as well as jidota's own lines.
    /// </summary>
    public static string NoBareKeys(string text)
    {
        var lines = text.Split('\n');
        var inFence = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (Fence().IsMatch(lines[i]))
            {
                inFence = !inFence;
                continue;
            }
            if (!inFence)
                lines[i] = CodeOrBareKey().Replace(lines[i], m => m.Groups["bare"].Success ? $"`{m.Value}`" : m.Value);
        }
        return string.Join('\n', lines);
    }

    /// <summary>An ADO work item as branch-to-pr names it on a GitHub host (<c>ADO &lt;id&gt; &lt;title&gt;</c>); a GitHub issue by its URL.</summary>
    private static string Named(JobWorkItem item)
    {
        var title = string.IsNullOrWhiteSpace(item.Title) ? "" : " — " + item.Title.Trim();
        return item.Tracker == Tracker.AzureDevOps ? $"- ADO {item.ItemId}{title}" : $"- {item.ItemId}{title}";
    }

    private static string Word(Verdict verdict) => verdict switch
    {
        Verdict.Pass => "PASS",
        Verdict.Changes => "CHANGES",
        Verdict.Invalid => "INVALID",
        _ => "pending",
    };

    /// <summary>(title, body) of every <c>## </c> section, as <c>sections</c> of <c>factory.py</c>.</summary>
    private static List<(string Title, string Body)> Sections(string text)
    {
        text = text.Replace("\r\n", "\n");
        var heads = Section().Matches(text);
        return [.. heads.Select((h, i) => (h.Groups[1].Value.Trim(),
            text[(h.Index + h.Length)..(i + 1 < heads.Count ? heads[i + 1].Index : text.Length)].Trim()))];
    }
}

/// <summary>
/// The pr stage (ARCHITECTURE.md §4 pr, §7.1, §7.2; ticket 24): delivers an approved or escalated job as a draft PR
/// into its start branch, on GitHub or Azure DevOps. Never marks a PR ready, approves or merges it, and pushes
/// only <c>factory/&lt;job-id&gt;</c>, never with force (Invariant 2).
/// </summary>
/// <remarks>
/// Idempotent on re-run (§7.2): the push of a branch already pushed changes nothing, and an open PR of the branch
/// is updated, not duplicated.
/// </remarks>
internal sealed class PullRequestDelivery(
    IGitHost git,
    IGitHubHost gitHub,
    IAzureDevOpsHost azureDevOps,
    JidotaDatabase database,
    StatusWriter status,
    JidotaPaths paths,
    ISecretMasker masker,
    ILogger<PullRequestDelivery> logger) : IPullRequestStage
{
    /// <summary>The needs-human reason of a push or PR failure after its retries.</summary>
    public static string Failed(string message) => $"draft PR failed: {message}";

    /// <summary>The needs-human reason of a worktree with uncommitted changes: the PR is refused.</summary>
    public static string DirtyWorktree(string worktree) => $"the worktree {worktree} has uncommitted changes, PR refused";

    public async Task DeliverAsync(string jobId, bool escalated, CancellationToken cancellationToken = default)
    {
        using var scope = logger.BeginScope(new Dictionary<string, object> { ["job_id"] = jobId });
        Job job;
        List<ReviewRound> rounds;
        List<JobWorkItem> scopeItems;
        await using (var db = database.CreateContext())
        {
            job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false)
                  ?? throw new InvalidOperationException($"No job {jobId}.");
            rounds = await db.ReviewRounds.AsNoTracking().Where(r => r.JobId == jobId).OrderBy(r => r.Number)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
            // The job's (scope) work items, stored at its creation (ticket 25); none of its (context) ones.
            scopeItems = await db.JobWorkItems.AsNoTracking().Where(w => w.JobId == jobId).OrderBy(w => w.ItemId)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        }

        var repository = RemoteRepository.Parse(job.CodeRepository)
            ?? throw new InvalidOperationException($"Job {jobId}: code_repo '{job.CodeRepository}': {RemoteRepository.UnknownHost}");

        // Nothing is pushed from a worktree with uncommitted changes: they would be missing from the PR. Needs human
        // rather than an error, so the job never waits at pr with no PR.
        if ((await git.UncommittedChangesAsync(jobId, cancellationToken).ConfigureAwait(false)).Count > 0)
        {
            await NeedsHumanAsync(job, DirtyWorktree(job.Worktree), pullRequest: null, changes: null, cancellationToken).ConfigureAwait(false);
            return;
        }

        // What the job delivers (ticket 25), read before the push: stored with whatever ends this delivery.
        var changes = await ChangesAsync(job, cancellationToken).ConfigureAwait(false);

        var jobFolder = JobFiles.JobFolder(paths, jobId);
        var body = PullRequestDescription.Build(new PullRequestDescriptionInput(job, repository.Kind, escalated,
            ReadIfExists(Path.Combine(jobFolder, JobFiles.BuildFile)), ReadIfExists(Path.Combine(jobFolder, JobFiles.DecisionFile)),
            rounds, scopeItems), masker);
        var subject = JobNaming.CommitSubject(job);

        PullRequestRef? pullRequest = null;
        try
        {
            // Only factory/<job-id>, never with force (Invariant 2): the git host takes a job id, not a branch.
            var pushed = await git.PushAsync(jobId, cancellationToken).ConfigureAwait(false);
            if (pushed.Failure is { } failure)
                throw new CliFailureException(failure);

            bool updated;
            if (repository.Kind == HostKind.GitHub)
            {
                var repo = $"{repository.Owner}/{repository.Name}";
                pullRequest = await gitHub.FindOpenPullRequestAsync(repo, job.Branch, cancellationToken).ConfigureAwait(false);
                updated = pullRequest is not null;
                if (pullRequest is not null)
                    await gitHub.UpdatePullRequestAsync(repo, pullRequest.Number, subject, body, cancellationToken).ConfigureAwait(false);
                else
                    pullRequest = await gitHub.CreateDraftPullRequestAsync(repo, job.StartBranch, job.Branch, subject, body, cancellationToken)
                        .ConfigureAwait(false);
            }
            else
            {
                // The description is cut to 4000 characters, pointing to the job folder, by the host (ticket 10).
                pullRequest = await azureDevOps.FindOpenPullRequestAsync(repository, job.Branch, cancellationToken).ConfigureAwait(false);
                updated = pullRequest is not null;
                if (pullRequest is not null)
                    await azureDevOps.UpdatePullRequestAsync(repository, pullRequest.Number, subject, body, jobFolder, cancellationToken)
                        .ConfigureAwait(false);
                else
                    pullRequest = await azureDevOps.CreateDraftPullRequestAsync(repository, job.StartBranch, job.Branch, subject, body, jobFolder,
                        cancellationToken).ConfigureAwait(false);
                await azureDevOps.LinkWorkItemsAsync(repository, pullRequest.Number, WorkItemsToLink(repository.Kind, scopeItems), cancellationToken)
                    .ConfigureAwait(false);
            }

            logger.LogInformation("Job {job}: draft PR {url} {action}", jobId, pullRequest.Url, updated ? "updated" : "created");
        }
        catch (CliFailureException e)
        {
            // A PR already opened when a later call failed (the work item link) is kept with the job.
            await NeedsHumanAsync(job, Failed(e.Failure.Message), pullRequest, changes, cancellationToken).ConfigureAwait(false);
            return;
        }

        var host = repository.Kind == HostKind.GitHub ? PullRequestHost.GitHub : PullRequestHost.AzureDevOps;
        Func<JidotaDbContext, CancellationToken, Task> store = (db, ct) => StoreAsync(db, jobId, host, pullRequest, changes, ct);
        // Escalated: the job stays where the loop has it, which then sends it to a human (ticket 23). Otherwise it is
        // at pr, with the PR stored in the same transaction (§5 Integrity); already at pr, only the PR is stored.
        if (escalated || job.Stage == JobStage.Pr)
            await database.InTransactionAsync(store, cancellationToken).ConfigureAwait(false);
        else
            await status.TransitionAsync(new JobTransition { JobId = jobId, To = JobStage.Pr }, store, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The work items linked to the PR: the ADO <c>(scope)</c> ones, on an Azure DevOps host only.</summary>
    public static IReadOnlyList<int> WorkItemsToLink(HostKind host, IEnumerable<JobWorkItem> scopeItems) =>
        host != HostKind.AzureDevOps
            ? []
            : [.. scopeItems.Where(w => w.Tracker == Tracker.AzureDevOps)
                .Select(w => int.TryParse(w.ItemId, out var id) ? id : 0).Where(id => id > 0).Distinct()];

    private async Task NeedsHumanAsync(Job job, string reason, PullRequestRef? pullRequest, JobChanges? changes, CancellationToken cancellationToken)
    {
        var host = RemoteRepository.Parse(job.CodeRepository)!.Kind == HostKind.GitHub ? PullRequestHost.GitHub : PullRequestHost.AzureDevOps;
        await status.TransitionAsync(new JobTransition { JobId = job.Id, To = JobStage.NeedsHuman, Reason = reason },
            (db, ct) => StoreAsync(db, job.Id, host, pullRequest, changes, ct),
            cancellationToken).ConfigureAwait(false);
        logger.LogWarning("Job {job} → needs-human: {reason}", job.Id, reason);
    }

    /// <summary>
    /// The PR in <c>pull_requests</c>: one row per PR (its URL), open; and the diff and commits of the delivery (ticket 25).
    /// Either may be absent: a delivery that failed before its PR, or whose changes could not be read.
    /// </summary>
    private static async Task StoreAsync(JidotaDbContext db, string jobId, PullRequestHost host, PullRequestRef? pullRequest, JobChanges? changes,
        CancellationToken cancellationToken)
    {
        if (changes is not null)
            await JobResults.StoreChangesAsync(db, jobId, changes, cancellationToken).ConfigureAwait(false);
        if (pullRequest is null)
            return;
        var row = await db.PullRequests.SingleOrDefaultAsync(p => p.Url == pullRequest.Url, cancellationToken).ConfigureAwait(false);
        if (row is null)
            db.PullRequests.Add(new PullRequestRecord { JobId = jobId, Host = host, Number = pullRequest.Number, Url = pullRequest.Url });
        else
            row.State = PullRequestState.Open;
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Diff, diff stat and commits of the job branch (ticket 08). A git read that fails leaves them absent, as stored at the
    /// last delivery, rather than holding the PR back: the result is a record, the PR is the delivery.
    /// </summary>
    private async Task<JobChanges?> ChangesAsync(Job job, CancellationToken cancellationToken)
    {
        try
        {
            return await git.ChangesAsync(job.StartBranch, job.Id, cancellationToken).ConfigureAwait(false);
        }
        catch (GitCommandException e)
        {
            logger.LogWarning("Job {job}: diff and commits not recorded: {message}", job.Id, e.Message);
            return null;
        }
    }

    private static string ReadIfExists(string path) => File.Exists(path) ? File.ReadAllText(path) : "";
}
