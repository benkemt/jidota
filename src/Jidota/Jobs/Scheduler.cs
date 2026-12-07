using System.Collections.Concurrent;
using Jidota.Data;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>
/// An open job as the scheduler sees it: one not done nor cancelled (ARCHITECTURE.md §7.4). It holds its files
/// (<c>touches</c>) in its repository whatever its stage, and a slot only while it runs.
/// </summary>
/// <param name="Id">The job id; <c>null</c> for a ticket whose job is being created (<see cref="Scheduler"/>).</param>
/// <param name="CodeRepository">The ticket's <c>code_repo</c>, as written.</param>
internal sealed record OpenJob(string? Id, string TicketUrl, string CodeRepository, IReadOnlyList<string> Touches, JobStage Stage)
{
    public static OpenJob From(Job job) => new(job.Id, job.TicketUrl, job.CodeRepository, job.Touches, job.Stage);
}

/// <summary>A <c>depends_on</c> of a ticket and the Status its issue has in the Project.</summary>
/// <param name="DependsOn">The value as written in <c>depends_on</c> (<c>T1</c>).</param>
/// <param name="Ticket">The dependency's issue URL.</param>
/// <param name="Status">Its Status in the Project; <c>null</c> when it has none.</param>
internal sealed record DependencyStatus(string DependsOn, string Ticket, string? Status);

/// <summary>
/// What the scheduler decided for one Project item (ticket 26). <see cref="Ticket"/> is the issue URL, or the
/// item id for an item with no URL.
/// </summary>
internal abstract record SchedulerDecision(string Ticket)
{
    /// <summary>A pull request or a draft issue: never a ticket.</summary>
    public sealed record NotAnIssue(string Ticket) : SchedulerDecision(Ticket);

    /// <summary>
    /// The ticket has an open job (not done nor cancelled), <paramref name="JobId"/>; <c>null</c> while that job is
    /// being created by another request.
    /// </summary>
    public sealed record HasOpenJob(string Ticket, string? JobId) : SchedulerDecision(Ticket);

    /// <summary>A spec issue (yaml <c>child_specs</c>): never started; its Status comes from its tickets.</summary>
    public sealed record SpecIssue(string Ticket) : SchedulerDecision(Ticket);

    /// <summary>A <c>[HUMAN]</c> ticket: never started; as a dependency it is done when its Status is Done.</summary>
    public sealed record Human(string Ticket) : SchedulerDecision(Ticket);

    /// <summary>The Status is not Ready (<c>null</c>: the item has none).</summary>
    public sealed record NotReady(string Ticket, string? Status) : SchedulerDecision(Ticket);

    /// <summary>A closed issue at Ready: ignored.</summary>
    public sealed record Closed(string Ticket) : SchedulerDecision(Ticket);

    /// <summary>No job; the ticket is set to Needs human with <paramref name="Reason"/>.</summary>
    public sealed record NeedsHuman(string Ticket, string Reason) : SchedulerDecision(Ticket);

    /// <summary>A dependency is not Done: the ticket waits, Ready. <paramref name="Dependencies"/> are all of them.</summary>
    public sealed record Waiting(string Ticket, IReadOnlyList<DependencyStatus> Dependencies) : SchedulerDecision(Ticket)
    {
        public IEnumerable<DependencyStatus> NotDone => Dependencies.Where(d => d.Status != ProjectStatus.Done);
    }

    /// <summary>No free slot, or the touches overlap an open job of the repository: stays Ready, started at a later poll.</summary>
    public sealed record Busy(string Ticket, string Reason) : SchedulerDecision(Ticket);

    /// <summary>Eligible: the job can be created from <paramref name="Request"/>.</summary>
    public sealed record Eligible(string Ticket, JobRequest Request) : SchedulerDecision(Ticket);

    /// <summary>Eligible, and a host failed after its retries: stays Ready, the next poll tries again.</summary>
    public sealed record Deferred(string Ticket, string Reason) : SchedulerDecision(Ticket);

    /// <summary>The job is created (ticket 22).</summary>
    public sealed record Started(string Ticket, Job Job) : SchedulerDecision(Ticket);

    /// <summary>jidota is stopping (<c>jidota stop</c>, ticket 30): no new job starts; the ticket stays as it is.</summary>
    public sealed record Stopping(string Ticket) : SchedulerDecision(Ticket);
}

/// <summary>
/// Which tickets may start (ARCHITECTURE.md §2 The Project is the queue, §7.4, §11 Caught at validation and
/// before the side effect, Invariant 8; ticket 26). Pure: it reads the Project items and the open jobs it is
/// given, and writes nothing; <see cref="Scheduler"/> acts on its decision.
/// </summary>
internal static class SchedulerRules
{
    /// <summary>The stages that take a slot (§7.4): pr, needs-human and blocked do not, yet still hold their files.</summary>
    public static readonly IReadOnlySet<JobStage> Running =
        new HashSet<JobStage> { JobStage.Created, JobStage.Build, JobStage.Review, JobStage.Rework, JobStage.Approve };

    /// <summary>The stages of a job that is over: it holds neither a slot nor its files.</summary>
    public static readonly IReadOnlySet<JobStage> Closed = new HashSet<JobStage> { JobStage.Done, JobStage.Cancelled };

    /// <summary>How a dependency was found done, the <c>found done</c> column of <c>spec.md</c> (ticket 19).</summary>
    public const string FoundDone = "Status Done";

    /// <summary>
    /// The decision for <paramref name="item"/>, at the time of the call.
    /// </summary>
    /// <param name="item">The Project item to start.</param>
    /// <param name="issueOpen">Whether its issue is open; read only for an item at Ready.</param>
    /// <param name="items">Every item of the Project: the spec, the spec's tickets and their Status.</param>
    /// <param name="openJobs">The open jobs, every repository, including the tickets being started.</param>
    /// <param name="parallelJobs">The parallel-jobs limit (<c>config.json</c>, 3).</param>
    public static SchedulerDecision Evaluate(
        ProjectItem item, bool issueOpen, IReadOnlyList<ProjectItem> items, IReadOnlyList<OpenJob> openJobs, int parallelJobs)
    {
        var content = item.Content;
        if (content is not { Type: "Issue", Url: { } url })
            return new SchedulerDecision.NotAnIssue(content.Url ?? item.Id);

        // A ticket with an open job is never started again, whatever its Status says: a Ready set by hand while
        // its job is open is put back by the poller (§11, ticket 27).
        if (openJobs.FirstOrDefault(j => j.TicketUrl == url) is { } open)
            return new SchedulerDecision.HasOpenJob(url, open.Id);

        var parsed = IssueParser.ParseProjectItem(content.Title, content.Body);
        if (parsed is ParsedIssue.Spec)
            return new SchedulerDecision.SpecIssue(url);
        // [HUMAN] is read from the issue title, so a human task is never started, nor sent to Needs human for its yaml.
        if (content.Title.Contains(IssueParser.HumanTag, StringComparison.Ordinal))
            return new SchedulerDecision.Human(url);
        if (item.Status != ProjectStatus.Ready)
            return new SchedulerDecision.NotReady(url, item.Status);
        // Before any validation: a closed issue left at Ready is ignored, never sent to Needs human.
        if (!issueOpen)
            return new SchedulerDecision.Closed(url);
        if (parsed is not ParsedIssue.Ticket { Value: var ticket })
            return new SchedulerDecision.NeedsHuman(url, IssueParser.InvalidTicketYaml);

        var built = Request(item, ticket, items);
        if (built.Refused is { } refused)
            return new SchedulerDecision.NeedsHuman(url, refused);

        // The Status is the only source of truth for a dependency, never the commit subject: a host rewrites the
        // squash message of a merged PR (trap of §11).
        if (built.Dependencies.Any(d => d.Status != ProjectStatus.Done))
            return new SchedulerDecision.Waiting(url, built.Dependencies);

        if (Busy(ticket, openJobs, parallelJobs) is { } busy)
            return new SchedulerDecision.Busy(url, busy);

        return new SchedulerDecision.Eligible(url, built.Request!);
    }

    /// <summary>What <see cref="Request"/> built: the request, or why there is none, and every dependency with its Status.</summary>
    internal sealed record BuiltRequest(JobRequest? Request, string? Refused, IReadOnlyList<DependencyStatus> Dependencies);

    /// <summary>
    /// The request of the job of <paramref name="ticket"/>, the ticket of <paramref name="item"/>: what <c>spec.md</c> copies
    /// of it, of its spec and of its dependencies (ticket 22), each dependency found done by its Status. Also used to resume a
    /// job left at <c>created</c> (<see cref="Recovery"/>, ticket 30), whose <c>spec.md</c> is written from the Project.
    /// </summary>
    public static BuiltRequest Request(ProjectItem item, TicketIssue ticket, IReadOnlyList<ProjectItem> items)
    {
        var url = item.Content.Url!;
        // A ticket is turned into a job with its spec (spec.md, job_work_items): one it cannot reach is invalid
        // input, which goes to Needs human with the reason (§9.2 Invalid input).
        if (ticket.ParentSpec is not { } specUrl)
            return new BuiltRequest(null, "parent_spec is missing from the ticket", []);
        if (items.FirstOrDefault(i => i.Content.Url == specUrl) is not { } spec)
            return new BuiltRequest(null, $"the parent spec {specUrl} is not in the Project", []);

        // The spec's tickets are the Project items whose yaml names it as parent_spec, [HUMAN] tickets included, as
        // StatusWriter counts them for the Status of the spec (ticket 21).
        var specTickets = items
            .Where(i => i.Content.Url is not null)
            .Select(i => (Item: i, Parsed: IssueParser.ParseProjectItem(i.Content.Title, i.Content.Body)))
            .Where(t => t.Parsed is ParsedIssue.Ticket { Value.ParentSpec: var parent } && parent == specUrl)
            .Select(t => (t.Item, Ticket: ((ParsedIssue.Ticket)t.Parsed).Value))
            .ToList();
        if (IssueParser.CheckDependencies(ticket, specTickets.Select(t => t.Ticket.Id), specUrl) is { } unknown)
            return new BuiltRequest(null, unknown, []);

        var dependencies = ticket.DependsOn
            .Select(id => specTickets.First(t => t.Ticket.Id == id))
            .ToList();
        var states = dependencies.Select(d => new DependencyStatus(d.Ticket.Id, d.Item.Content.Url!, d.Item.Status)).ToList();

        var request = new JobRequest(
            ticket,
            url,
            item.Content.Body,
            specUrl,
            spec.Content.Title,
            spec.Content.Body,
            [.. dependencies.Select(d => new JobDependency(
                d.Ticket.Id,
                d.Item.Content.Url!,
                d.Ticket.Key,
                d.Ticket.Title,
                // A [HUMAN] ticket has no commit (ticket 19).
                d.Ticket.IsHuman ? null : JobNaming.CommitSubject(d.Ticket.Id, d.Ticket.Title, JobNaming.TicketKey(d.Ticket.Key, d.Item.Content.Url!)),
                FoundDone))]);
        return new BuiltRequest(request, null, states);
    }

    /// <summary>
    /// Why <paramref name="ticket"/> cannot run now (Invariant 8), or <c>null</c>: running jobs at the limit, across
    /// all repositories; or its touches overlapping those of an open job of its repository (a ticket with no
    /// touches overlaps every one, so it runs alone there).
    /// </summary>
    public static string? Busy(TicketIssue ticket, IReadOnlyList<OpenJob> openJobs, int parallelJobs)
    {
        var holding = openJobs.Where(j => !Closed.Contains(j.Stage)).ToList();
        var running = holding.Count(j => Running.Contains(j.Stage));
        if (running >= parallelJobs)
            return $"{running} running jobs, at the parallel-jobs limit of {parallelJobs}";

        // A code_repo that names no known host has no repository to share: job creation refuses it (ticket 22).
        if (RepositoryKey(ticket.CodeRepo) is not { } repository)
            return null;
        foreach (var job in holding)
        {
            var shared = Touches.Overlap(repository, ticket.Touches, RepositoryKey(job.CodeRepository) ?? job.CodeRepository, job.Touches);
            if (shared.Count > 0)
                return $"touches overlap {(job.Id is null ? $"the job being created for {job.TicketUrl}" : $"job {job.Id}")}: {string.Join(", ", shared)}";
        }
        return null;
    }

    /// <summary>The repository key (§7.4: every form of one remote gives the same), <c>null</c> for an unknown host.</summary>
    public static string? RepositoryKey(string? codeRepo) =>
        codeRepo is null ? null : RemoteRepository.Parse(codeRepo)?.Key;
}

/// <summary>
/// Decides which tickets start now, whether the request comes from the poller, the CLI or the dashboard
/// (ARCHITECTURE.md §7.4, ticket 26), and starts them through <see cref="JobCreation"/>.
/// </summary>
/// <remarks>
/// <para>
/// Serialized (§7.4): the checks of eligibility, slots and touches and the creation of the job happen under one
/// in-process lock and in one transaction. The clone or fetch (<see cref="JobCreation.PrepareAsync"/>) runs outside
/// the lock, as does the checkout of the worktree (<see cref="JobCreation.AfterCommitAsync"/>): on a large
/// repository either would hold every other decision (trap of §11). So a ticket is checked twice: once under the
/// lock before its fetch, to fetch only for a ticket that may start; then again, with the creation, under the lock
/// and in the transaction, from the open jobs of that moment.
/// </para>
/// <para>
/// A ticket between its first check and its creation is held as an open job with no id: a second request for it
/// is refused, and its touches and its slot count against the others before its job exists.
/// </para>
/// <para>One instance per machine (§7.4): this lock is enough only because the instance lock of <c>serve</c> holds.</para>
/// <para>During a drain stop (<paramref name="stop"/>, ticket 30) no job starts.</para>
/// </remarks>
internal sealed class Scheduler(
    JobCreation creation,
    IGitHubHost gitHub,
    JidotaDatabase database,
    StatusWriter status,
    JidotaConfig config,
    ILogger<Scheduler> logger,
    IJobRunner? runner = null,
    StopSignal? stop = null)
{
    private readonly SemaphoreSlim _lock = new(1, 1);

    /// <summary>The tickets whose job is being created, by ticket URL; read and written under <see cref="_lock"/>.</summary>
    private readonly Dictionary<string, OpenJob> _starting = new(StringComparer.Ordinal);

    /// <summary>
    /// One lock per repository for the clone or fetch: two starts in one repository never run git in its clone at
    /// the same time, without holding the scheduler lock.
    /// </summary>
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _clones = new(StringComparer.Ordinal);

    /// <summary>
    /// The poll (ticket 27): every Ready issue of the Project, in the order of the Project items. The architecture
    /// does not order eligible tickets; the item order is the one a human sees and can change on the board, so it
    /// is the one used. Each ticket is decided from the jobs the previous ones started.
    /// </summary>
    /// <returns>One decision per Ready issue, in that order.</returns>
    public async Task<IReadOnlyList<SchedulerDecision>> ScheduleAsync(IReadOnlyList<ProjectItem> items, CancellationToken cancellationToken = default)
    {
        var decisions = new List<SchedulerDecision>();
        foreach (var item in items.Where(i => i.Status == ProjectStatus.Ready && i.Content is { Type: "Issue", Url: not null }))
            decisions.Add(await StartAsync(item, items, cancellationToken).ConfigureAwait(false));
        return decisions;
    }

    /// <summary>
    /// Starts <paramref name="item"/> if it is eligible now (the poll, or <c>jidota run</c>, ticket 29). Ineligible
    /// cases behave as in §11: Needs human with the reason, ignored, or left Ready for a later poll.
    /// </summary>
    /// <param name="items">Every item of the Project, read by the caller: the spec and the Status of the dependencies.</param>
    /// <param name="startedBy">The user of a <c>jidota run</c> (ticket 29), recorded with the job's creation; <c>null</c>: the poll.</param>
    public async Task<SchedulerDecision> StartAsync(ProjectItem item, IReadOnlyList<ProjectItem> items, CancellationToken cancellationToken = default,
        string? startedBy = null)
    {
        // jidota stop: no new job starts (§6, ticket 30); the ticket keeps its Status, and a later start takes it up.
        if (stop?.IsStopping == true)
            return Report(new SchedulerDecision.Stopping(item.Content.Url ?? item.Id));

        // The issue state is not in the Project item list: read for a Ready issue only, outside the lock.
        var issueOpen = true;
        if (item is { Status: ProjectStatus.Ready, Content: { Type: "Issue", Repository: { } repository, Number: { } number } })
        {
            try
            {
                var issue = await gitHub.IssueAsync(repository, number, cancellationToken).ConfigureAwait(false);
                issueOpen = issue.State != "CLOSED";
            }
            catch (CliFailureException e)
            {
                return Report(new SchedulerDecision.Deferred(item.Content.Url ?? item.Id, $"cannot read the issue: {e.Message}"));
            }
        }

        SchedulerDecision decision;
        await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            decision = SchedulerRules.Evaluate(item, issueOpen, items, await OpenJobsAsync(except: null, cancellationToken).ConfigureAwait(false),
                config.ParallelJobs);
            if (decision is SchedulerDecision.Eligible eligible)
                _starting[eligible.Ticket] = Starting(eligible.Request);
        }
        finally
        {
            _lock.Release();
        }

        if (decision is not SchedulerDecision.Eligible chosen)
            return await ActAsync(decision, item, cancellationToken).ConfigureAwait(false);

        try
        {
            // Each outcome is logged where it is decided: by the creation (ticket 22) or by ActAsync.
            var decided = await CreateAsync(chosen, item, issueOpen, items, startedBy, cancellationToken).ConfigureAwait(false);
            // A job created at build starts its builder at once, in the background (ticket 29); one sent to needs-human
            // by its checkout has nothing to run.
            if (decided is SchedulerDecision.Started { Job: var job } && SchedulerRules.Running.Contains(job.Stage))
                runner?.Start(job.Id);
            return decided;
        }
        finally
        {
            await _lock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            _starting.Remove(chosen.Ticket);
            _lock.Release();
        }
    }

    private async Task<SchedulerDecision> CreateAsync(
        SchedulerDecision.Eligible eligible, ProjectItem item, bool issueOpen, IReadOnlyList<ProjectItem> items, string? startedBy,
        CancellationToken cancellationToken)
    {
        var clone = _clones.GetOrAdd(SchedulerRules.RepositoryKey(eligible.Request.Ticket.CodeRepo) ?? eligible.Request.Ticket.CodeRepo ?? "",
            _ => new SemaphoreSlim(1, 1));
        JobCreationOutcome outcome;
        await clone.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            outcome = await creation.PrepareAsync(eligible.Request, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            clone.Release();
        }

        if (outcome is JobCreationOutcome.Prepared prepared)
        {
            SchedulerDecision? refused = null;
            await _lock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                // The checks again, with the creation, under the lock and in one transaction (§7.4): another ticket
                // may have taken the last slot or the same files while this one was fetched.
                await database.InTransactionAsync(async (db, ct) =>
                {
                    var openJobs = await OpenJobsAsync(db, except: eligible.Ticket, ct).ConfigureAwait(false);
                    var again = SchedulerRules.Evaluate(item, issueOpen, items, openJobs, config.ParallelJobs);
                    if (again is SchedulerDecision.Eligible)
                        outcome = await creation.CreateAsync(db, prepared.Job, ct, startedBy).ConfigureAwait(false);
                    else
                        refused = again;
                }, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _lock.Release();
            }
            if (refused is not null)
                return await ActAsync(refused, item, cancellationToken).ConfigureAwait(false);
        }

        // Outside the lock: the Status, the checkout of the worktree, spec.md (ticket 22); Needs human for a refusal.
        outcome = await creation.AfterCommitAsync(outcome, cancellationToken).ConfigureAwait(false);
        return outcome switch
        {
            JobCreationOutcome.Created created => new SchedulerDecision.Started(eligible.Ticket, created.Job),
            JobCreationOutcome.NeedsHuman needsHuman => new SchedulerDecision.NeedsHuman(eligible.Ticket, needsHuman.Reason),
            JobCreationOutcome.Deferred deferred => new SchedulerDecision.Deferred(eligible.Ticket, deferred.Reason),
            _ => throw new InvalidOperationException($"{outcome.GetType().Name} is no outcome of a committed creation."),
        };
    }

    /// <summary>What an ineligible decision does: the ticket to Needs human, or a log line.</summary>
    private async Task<SchedulerDecision> ActAsync(SchedulerDecision decision, ProjectItem item, CancellationToken cancellationToken)
    {
        if (decision is SchedulerDecision.NeedsHuman needsHuman)
        {
            // §11 Caught at validation: no job; the ticket goes to Needs human with the reason, which is logged.
            logger.LogWarning("Ticket {ticket} not started, set to Needs human: {reason}", needsHuman.Ticket, needsHuman.Reason);
            await status.TryWriteTicketAsync(needsHuman.Ticket, ProjectStatus.NeedsHuman, cancellationToken).ConfigureAwait(false);
            return decision;
        }
        if (decision is SchedulerDecision.Human && item.Status == ProjectStatus.Ready)
            logger.LogWarning("Ticket {ticket} is a [HUMAN] ticket set to Ready: ignored, jidota never starts one", decision.Ticket);
        return Report(decision);
    }

    private SchedulerDecision Report(SchedulerDecision decision)
    {
        switch (decision)
        {
            case SchedulerDecision.Waiting waiting:
                logger.LogInformation("Ticket {ticket} waits for its dependencies: {dependencies}", waiting.Ticket,
                    string.Join(", ", waiting.NotDone.Select(d => $"{d.DependsOn} ({d.Ticket}) is {d.Status ?? "without Status"}")));
                break;
            case SchedulerDecision.Busy busy:
                logger.LogInformation("Ticket {ticket} stays Ready, started at a later poll: {reason}", busy.Ticket, busy.Reason);
                break;
            case SchedulerDecision.Deferred deferred:
                logger.LogWarning("Ticket {ticket} not started, stays Ready for the next poll: {reason}", deferred.Ticket, deferred.Reason);
                break;
            case SchedulerDecision.Stopping stopping:
                logger.LogInformation("Ticket {ticket} not started: jidota is stopping", stopping.Ticket);
                break;
            case SchedulerDecision.Closed or SchedulerDecision.SpecIssue or SchedulerDecision.NotAnIssue:
                logger.LogDebug("Project item {ticket} is never started ({decision})", decision.Ticket, decision.GetType().Name);
                break;
        }
        return decision;
    }

    private static OpenJob Starting(JobRequest request) =>
        new(null, request.TicketUrl, request.Ticket.CodeRepo ?? "", request.Ticket.Touches, JobStage.Created);

    private async Task<IReadOnlyList<OpenJob>> OpenJobsAsync(string? except, CancellationToken cancellationToken)
    {
        await using var db = database.CreateContext();
        return await OpenJobsAsync(db, except, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// The open jobs of the database, and the tickets being started but <paramref name="except"/> (the caller's own).
    /// Read under <see cref="_lock"/>.
    /// </summary>
    private async Task<IReadOnlyList<OpenJob>> OpenJobsAsync(JidotaDbContext db, string? except, CancellationToken cancellationToken)
    {
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.Stage != JobStage.Done && j.Stage != JobStage.Cancelled)
            .OrderBy(j => j.Id)
            .ToListAsync(cancellationToken).ConfigureAwait(false);
        return [.. jobs.Select(OpenJob.From), .. _starting.Values.Where(s => s.TicketUrl != except)];
    }
}
