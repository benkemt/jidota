using Jidota.Data;
using Jidota.Hosts;
using Jidota.Spec;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Jidota.Jobs;

/// <summary>
/// The names of the Status options of the Project jidota reads and writes (ARCHITECTURE.md §2, §4). The
/// Project has Todo, Ready, In Progress and Done; <c>jidota init</c> adds In Review and Needs human
/// (ticket 13). Options are found by these exact names.
/// </summary>
internal static class ProjectStatus
{
    public const string Todo = "Todo";
    public const string Ready = "Ready";
    public const string InProgress = "In Progress";
    public const string InReview = "In Review";
    public const string NeedsHuman = "Needs human";
    public const string Done = "Done";
}

/// <summary>
/// The one place that says which Status a ticket and its spec must have for a job (ARCHITECTURE.md §4 The
/// job state machine, feature "Ready tickets picked up from the GitHub Project", ticket 21). Pure: the
/// writing is <see cref="StatusWriter"/>'s.
/// </summary>
internal static class StatusMapping
{
    /// <summary>
    /// The Status of the ticket of a job at <paramref name="stage"/>. Done comes only from the stage done,
    /// which is reached only when the PR is merged (Invariant 1): no other stage maps to it.
    /// </summary>
    public static string TicketStatus(JobStage stage) => stage switch
    {
        // Running, including a rework after the PR is open.
        JobStage.Created or JobStage.Build or JobStage.Review or JobStage.Rework or JobStage.Approve => ProjectStatus.InProgress,
        // Draft PR open or updated.
        JobStage.Pr => ProjectStatus.InReview,
        // Escalated, out of rework rounds, PR closed without merge, clone or push failed.
        JobStage.Blocked or JobStage.NeedsHuman => ProjectStatus.NeedsHuman,
        JobStage.Cancelled => ProjectStatus.Todo,
        JobStage.Done => ProjectStatus.Done,
        _ => throw new ArgumentOutOfRangeException(nameof(stage), stage, "a stage with no Status"),
    };

    /// <summary>
    /// The Statuses that say a ticket has started: those jidota writes for a job. A ticket still at Todo or
    /// Ready (or with no Status) has not. Done counts as started, so a spec whose first ticket is already
    /// Done is In Progress.
    /// </summary>
    private static readonly HashSet<string> Started =
        [ProjectStatus.InProgress, ProjectStatus.InReview, ProjectStatus.NeedsHuman, ProjectStatus.Done];

    /// <summary>
    /// The Status of a spec, from the Statuses of its tickets (<c>[HUMAN]</c> tickets included): Done when
    /// all are Done; In Progress from the first started ticket; <c>null</c> when none has started, and the
    /// spec is left as it is. jidota never sets a spec to Ready.
    /// </summary>
    public static string? SpecStatus(IReadOnlyCollection<string?> ticketStatuses)
    {
        if (ticketStatuses.Count > 0 && ticketStatuses.All(s => s == ProjectStatus.Done))
            return ProjectStatus.Done;
        return ticketStatuses.Any(s => s is not null && Started.Contains(s)) ? ProjectStatus.InProgress : null;
    }
}

/// <summary>A Status option jidota writes is missing from the Status field of the Project.</summary>
internal sealed class StatusOptionMissingException(GitHubProject project, string option)
    : Exception($"The Status field of the Project {project} has no option '{option}': run `jidota init` to add it.")
{
    public string Option { get; } = option;
}

/// <summary>
/// Writes the Status of a job's ticket, and of its spec, to the Project after the database commit
/// (ARCHITECTURE.md §5 Integrity, §7.1 Status write, ticket 21). The Status to write is committed with the
/// transition as the job's pending Status; this writes it, then clears it. A write that fails after the
/// retries of the host leaves it pending, and <see cref="WritePendingAsync"/>, called at each poll
/// (ticket 27), writes it again.
/// </summary>
/// <remarks>
/// A Status that already has the right value is left alone (§7.2): writing is idempotent on re-run.
/// </remarks>
internal sealed class StatusWriter(IGitHubHost gitHub, GitHubProject project, JidotaDatabase database, ILogger<StatusWriter> logger)
{
    /// <summary>
    /// A transition of a job, then the write of its Status: the Status of the new stage
    /// (<see cref="StatusMapping.TicketStatus"/>) is committed with the stage and the job event (§5), and
    /// written to GitHub only once that commit is done. A failed write does not undo nor fail the
    /// transition: it is logged and left pending for the next poll.
    /// </summary>
    public async Task<JobEvent> TransitionAsync(
        JobTransition transition,
        Func<JidotaDbContext, CancellationToken, Task>? alsoInTransaction = null,
        CancellationToken cancellationToken = default)
    {
        var status = StatusMapping.TicketStatus(transition.To);
        if (transition.StatusToWrite is { } given && given != status)
            throw new ArgumentException($"stage {transition.To} calls for the Status '{status}', not '{given}'", nameof(transition));

        var written = await database.TransitionAsync(transition with { StatusToWrite = status }, alsoInTransaction, cancellationToken)
            .ConfigureAwait(false);
        await TryWriteAsync(transition.JobId, items: null, cancellationToken).ConfigureAwait(false);
        return written;
    }

    /// <summary>
    /// Writes every Status left pending (ticket 27, step 5). <paramref name="items"/> are the Project items
    /// the poll has just read; <c>null</c> reads them. A job whose write fails again stays pending.
    /// </summary>
    /// <returns>The number of jobs whose pending Status was written and cleared.</returns>
    public async Task<int> WritePendingAsync(IReadOnlyList<ProjectItem>? items = null, CancellationToken cancellationToken = default)
    {
        List<string> pending;
        await using (var db = database.CreateContext())
            pending = await db.Jobs.AsNoTracking().Where(j => j.PendingStatus != null).OrderBy(j => j.Id).Select(j => j.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);
        if (pending.Count == 0)
            return 0;

        // One working copy for the whole pass: a job sees the Statuses written for the jobs before it, so
        // the last ticket of a spec to be written sets the spec Done.
        var current = items is null ? null : new List<ProjectItem>(items);
        var cleared = 0;
        foreach (var jobId in pending)
            if (await TryWriteAsync(jobId, current, cancellationToken).ConfigureAwait(false))
                cleared++;
        return cleared;
    }

    /// <summary>
    /// Puts back the Status of every ticket with an open job (not done nor cancelled) whose Status differs from the one
    /// of its job (ticket 27, step 4; §11: a Status changed by hand, or a ticket set to Ready while its job is open):
    /// while a job is open, only jidota writes the Status of its ticket (Invariant 1); only <c>cancel</c> stops a job.
    /// A job with a pending Status is left to <see cref="WritePendingAsync"/>, which writes it next.
    /// </summary>
    /// <param name="items">The Project items the poll has just read, updated with the Statuses written.</param>
    /// <returns>The number of tickets put back. A failed write is logged, and done again at the next poll.</returns>
    public async Task<int> RestoreAsync(List<ProjectItem> items, CancellationToken cancellationToken = default)
    {
        List<Job> jobs;
        await using (var db = database.CreateContext())
            jobs = await db.Jobs.AsNoTracking()
                .Where(j => j.Stage != JobStage.Done && j.Stage != JobStage.Cancelled && j.PendingStatus == null)
                .OrderBy(j => j.Id)
                .ToListAsync(cancellationToken).ConfigureAwait(false);

        ProjectStatusField? field = null;
        string? projectId = null;
        var restored = 0;
        foreach (var job in jobs)
        {
            var index = items.FindIndex(i => i.Content.Url == job.TicketUrl);
            var expected = StatusMapping.TicketStatus(job.Stage);
            if (index < 0 || items[index].Status == expected)
                continue;

            logger.LogWarning("Status of {ticket} is {status} while job {job} is open at {stage}: put back to {expected}",
                job.TicketUrl, items[index].Status ?? "none", job.Id, job.Stage, expected);
            try
            {
                field ??= await gitHub.StatusFieldAsync(project, cancellationToken).ConfigureAwait(false)
                          ?? throw new ConfigurationException($"The Project {project} has no single-select Status field: add one, then run `jidota init`.");
                projectId ??= await gitHub.ProjectIdAsync(project, cancellationToken).ConfigureAwait(false);
                await WriteItemAsync(projectId, field, items, index, expected, cancellationToken).ConfigureAwait(false);
                restored++;
            }
            catch (CliFailureException e)
            {
                logger.LogWarning("Status of {ticket} not put back, done again at the next poll: {message}", job.TicketUrl, e.Message);
            }
            catch (Exception e) when (e is StatusOptionMissingException or ConfigurationException)
            {
                logger.LogError("Status of {ticket} not put back: {message}", job.TicketUrl, e.Message);
            }
        }
        return restored;
    }

    /// <summary>
    /// Writes the pending Status of one job to its ticket, then the Status of its spec, and clears the
    /// pending Status. Nothing to write when none is pending.
    /// </summary>
    /// <param name="items">
    /// The Project items, <c>null</c> to read them. A list given is updated with the Statuses written.
    /// </param>
    /// <returns>Whether a pending Status was written and cleared.</returns>
    /// <exception cref="CliFailureException">A <c>gh</c> call failed after its retries; the Status stays pending.</exception>
    /// <exception cref="StatusOptionMissingException">The Project lacks the option; the Status stays pending.</exception>
    /// <exception cref="InvalidOperationException">Done pending on a job whose PR is not merged (Invariant 1).</exception>
    public async Task<bool> WriteAsync(string jobId, List<ProjectItem>? items = null, CancellationToken cancellationToken = default)
    {
        Job job;
        bool merged;
        await using (var db = database.CreateContext())
        {
            job = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == jobId, cancellationToken).ConfigureAwait(false)
                  ?? throw new InvalidOperationException($"No job {jobId}.");
            merged = await db.PullRequests.AnyAsync(p => p.JobId == jobId && p.State == PullRequestState.Merged, cancellationToken)
                .ConfigureAwait(false);
        }

        if (job.PendingStatus is not { } status)
            return false;

        // Invariant 1: Done is written only when the PR is merged. The stage done is reached only then, and
        // the merged PR is stored with that transition; anything else asking for Done is a defect, and is
        // refused rather than published.
        if (status == ProjectStatus.Done && (job.Stage != JobStage.Done || !merged))
            throw new InvalidOperationException(
                $"Job {job.Id} asks for the Status Done at stage {job.Stage} without a merged PR: Done is written only when the PR is merged.");

        var field = await gitHub.StatusFieldAsync(project, cancellationToken).ConfigureAwait(false)
                    ?? throw new ConfigurationException($"The Project {project} has no single-select Status field: add one, then run `jidota init`.");
        var projectId = await gitHub.ProjectIdAsync(project, cancellationToken).ConfigureAwait(false);
        items ??= [.. await gitHub.ItemsAsync(project, cancellationToken).ConfigureAwait(false)];

        var ticket = items.FindIndex(i => i.Content.Url == job.TicketUrl);
        if (ticket < 0)
            throw new CliFailureException(new CliFailure(CliFailureKind.NotFound,
                $"the ticket {job.TicketUrl} of job {job.Id} is not in the Project {project}"));
        await WriteItemAsync(projectId, field, items, ticket, status, cancellationToken).ConfigureAwait(false);

        await WriteSpecAsync(projectId, field, job, items, cancellationToken).ConfigureAwait(false);

        // Cleared only if still the Status just written: a transition committed meanwhile has set another
        // one, which stays pending for its own write.
        await using (var db = database.CreateContext())
            await db.Jobs.Where(j => j.Id == job.Id && j.PendingStatus == status)
                .ExecuteUpdateAsync(s => s.SetProperty(j => j.PendingStatus, (string?)null), cancellationToken).ConfigureAwait(false);
        return true;
    }

    // The spec's tickets are the Project items whose yaml names it as parent_spec, [HUMAN] tickets included.
    private async Task WriteSpecAsync(string projectId, ProjectStatusField field, Job job, List<ProjectItem> items, CancellationToken cancellationToken)
    {
        var spec = items.FindIndex(i => i.Content.Url == job.SpecUrl);
        if (spec < 0)
        {
            logger.LogWarning("The spec {spec} of job {job} is not in the Project {project}: its Status is not written",
                job.SpecUrl, job.Id, project);
            return;
        }

        var tickets = items
            .Where(i => IssueParser.ParseProjectItem(i.Content.Title, i.Content.Body) is ParsedIssue.Ticket { Value.ParentSpec: var parent }
                        && parent == job.SpecUrl)
            .Select(i => i.Status)
            .ToList();
        if (StatusMapping.SpecStatus(tickets) is { } specStatus)
            await WriteItemAsync(projectId, field, items, spec, specStatus, cancellationToken).ConfigureAwait(false);
    }

    private async Task WriteItemAsync(string projectId, ProjectStatusField field, List<ProjectItem> items, int index, string status,
        CancellationToken cancellationToken)
    {
        var item = items[index];
        // An option is looked up even when the item already has it: a missing option is said at once.
        if (!field.OptionIds.TryGetValue(status, out var optionId))
            throw new StatusOptionMissingException(project, status);
        if (item.Status == status)
            return;

        await gitHub.WriteStatusAsync(projectId, item.Id, field.FieldId, optionId, cancellationToken).ConfigureAwait(false);
        items[index] = item with { Status = status };
        logger.LogInformation("Status of {item} set to {status} (was {previous})", item.Content.Url, status, item.Status ?? "none");
    }

    /// <summary>
    /// Writes the Status of a ticket that has no job: Needs human for a ticket refused before its job was
    /// created (job creation, ticket 22; scheduler, ticket 26). Nothing is pending, as there is no job to hold
    /// it: a failed write is logged, and the ticket, still Ready, is taken up again at the next poll. Its spec
    /// is left as it is: a ticket refused before its job has not started.
    /// </summary>
    /// <returns>Whether the Status is now on the ticket.</returns>
    public async Task<bool> TryWriteTicketAsync(string ticketUrl, string status, CancellationToken cancellationToken = default)
    {
        // Invariant 1: Done comes only from a job whose PR is merged.
        if (status == ProjectStatus.Done)
            throw new ArgumentException("Done is written only for a job whose PR is merged.", nameof(status));
        try
        {
            var field = await gitHub.StatusFieldAsync(project, cancellationToken).ConfigureAwait(false)
                        ?? throw new ConfigurationException($"The Project {project} has no single-select Status field: add one, then run `jidota init`.");
            var projectId = await gitHub.ProjectIdAsync(project, cancellationToken).ConfigureAwait(false);
            List<ProjectItem> items = [.. await gitHub.ItemsAsync(project, cancellationToken).ConfigureAwait(false)];
            var ticket = items.FindIndex(i => i.Content.Url == ticketUrl);
            if (ticket < 0)
                throw new CliFailureException(new CliFailure(CliFailureKind.NotFound, $"the ticket {ticketUrl} is not in the Project {project}"));
            await WriteItemAsync(projectId, field, items, ticket, status, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (CliFailureException e)
        {
            logger.LogWarning("Status write of {ticket} failed, taken up again at the next poll: {message}", ticketUrl, e.Message);
        }
        catch (Exception e) when (e is StatusOptionMissingException or ConfigurationException)
        {
            logger.LogError("Status write of {ticket} refused: {message}", ticketUrl, e.Message);
        }
        return false;
    }

    /// <summary>
    /// <see cref="WriteAsync"/>, with a failure logged and left pending for the next poll (§7.1) rather than
    /// thrown at the job loop.
    /// </summary>
    public async Task<bool> TryWriteAsync(string jobId, List<ProjectItem>? items = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await WriteAsync(jobId, items, cancellationToken).ConfigureAwait(false);
        }
        catch (CliFailureException e)
        {
            logger.LogWarning("Status write of job {job} failed, left pending for the next poll: {message}", jobId, e.Message);
        }
        catch (Exception e) when (e is StatusOptionMissingException or ConfigurationException or InvalidOperationException)
        {
            logger.LogError("Status write of job {job} refused, left pending: {message}", jobId, e.Message);
        }
        return false;
    }
}
