using Jidota.Hosts;
using Jidota.Spec;

namespace Jidota.Data;

// The EF Core model of everything jidota owns in PostgreSQL (ARCHITECTURE.md §5, ticket 11). Table and
// column names are snake_case (JidotaDbContext). Enumerations are stored as the words the architecture
// uses for them (JidotaDbContext.Words), so a row read with plain SQL says what it means.

/// <summary>
/// One started ticket (table <c>jobs</c>). Created by the job creation stage (ticket 22); its stage is
/// changed only through <see cref="JidotaDatabase.TransitionAsync"/>; never deleted (§5): no API removes
/// one, and <see cref="JidotaDbContext"/> and the database both refuse it.
/// </summary>
internal sealed class Job
{
    /// <summary><c>&lt;seq&gt;-&lt;ticket id&gt;-&lt;slug&gt;</c>; seq from <see cref="JidotaDatabase.NextJobSequenceAsync"/>.</summary>
    public required string Id { get; set; }

    public required string TicketUrl { get; set; }

    /// <summary><c>T&lt;n&gt;</c>.</summary>
    public required string TicketId { get; set; }

    /// <summary>The ticket's <c>key</c> (<c>#&lt;n&gt;</c>), absent when the ticket has none.</summary>
    public string? Key { get; set; }

    /// <summary>
    /// The ticket's title. The ticket list names "spec URL and title"; both titles are kept, as
    /// factory.py's job did (<c>title</c>, <c>spec_title</c>), so neither reading of it is lost.
    /// </summary>
    public required string Title { get; set; }

    public required string SpecUrl { get; set; }

    public required string SpecTitle { get; set; }

    /// <summary>The ticket's <c>code_repo</c>.</summary>
    public required string CodeRepository { get; set; }

    public required string StartBranch { get; set; }

    /// <summary><c>factory/&lt;job-id&gt;</c>.</summary>
    public required string Branch { get; set; }

    /// <summary>Path of the worktree; a resumed job reuses the one recorded here (§7.2).</summary>
    public required string Worktree { get; set; }

    /// <summary>The ticket's <c>touches</c> (PostgreSQL <c>text[]</c>); empty: the job runs alone in its repository.</summary>
    public List<string> Touches { get; set; } = [];

    public JobStage Stage { get; set; } = JobStage.Created;

    /// <summary>Current review round; 0 before the first review.</summary>
    public int Round { get; set; }

    /// <summary>Why the job is at its stage (needs-human, blocked); replaced at each transition.</summary>
    public string? Reason { get; set; }

    /// <summary>
    /// The Status to write to the ticket in the Project (Project option name), committed with the
    /// transition that decides it (§5 Integrity) and written to GitHub after the commit. Still set when
    /// that write failed: the next poll writes it again (§7.1, ticket 21 clears it once written).
    /// </summary>
    public string? PendingStatus { get; set; }

    /// <summary>Session id of the builder, resumed by a rework (<c>--resume</c>).</summary>
    public Guid? BuilderSessionId { get; set; }

    /// <summary><c>git diff origin/&lt;start_branch&gt;...factory/&lt;job-id&gt;</c> at the last delivery (ticket 25).</summary>
    public string? Diff { get; set; }

    /// <summary><c>git diff --stat</c> of the same range as <see cref="Diff"/>, at the last delivery (ticket 25).</summary>
    public string? DiffStat { get; set; }

    /// <summary>Commits of the job branch at the last delivery (ticket 25), in a <c>jsonb</c> column.</summary>
    public List<JobCommitEntry> Commits { get; set; } = [];

    /// <summary>
    /// The <c>## Test counts</c> tables of <c>build.md</c>: the build's and each round's (ticket 25), in a
    /// <c>jsonb</c> column. Empty when <c>build.md</c> has none: absent, not an error.
    /// </summary>
    public List<TestCountsEntry> TestCounts { get; set; } = [];

    /// <summary>
    /// Rework rounds run by the job (ticket 25): + 1 at each transition to <c>rework</c>, a human rework included.
    /// Not reset by a human rework, unlike the rounds the round rules count against the limit (ticket 20).
    /// </summary>
    public int ReworkRounds { get; set; }

    /// <summary>First line of <c>decision.md</c> at the last approve (ticket 25): <c>APPROVE</c> or <c>ESCALATE</c>; absent before.</summary>
    public string? Decision { get; set; }

    /// <summary>First reason of <c>decision.md</c> (its first <c>- </c> line) at the last approve (ticket 25).</summary>
    public string? DecisionReason { get; set; }

    /// <summary>
    /// How the job ended (ticket 25), set by its last final transition (done, needs-human, blocked, cancelled) with
    /// <see cref="Reason"/>; absent while it runs or waits for its PR: a human action that sends it back to work
    /// clears it.
    /// </summary>
    public JobOutcome? Outcome { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}

/// <summary>The stages of the job state machine (§4), stored as <c>created</c> … <c>needs-human</c>.</summary>
internal enum JobStage
{
    Created,
    Build,
    Review,
    Rework,
    Approve,
    Pr,
    Blocked,
    NeedsHuman,
    Done,
    Cancelled,
}

/// <summary>Outcome of a job (ticket 25): <c>done</c>, <c>needs-human</c>, <c>blocked</c>, <c>cancelled</c>.</summary>
internal enum JobOutcome
{
    Done,
    NeedsHuman,
    Blocked,
    Cancelled,
}

/// <summary>One commit of the job branch: sha and subject, as <see cref="JobCommit"/> gives them.</summary>
internal sealed class JobCommitEntry
{
    public required string Sha { get; set; }

    public required string Subject { get; set; }
}

/// <summary>
/// One <c>## Test counts</c> table of <c>build.md</c> (builder.md): its Before and After rows of
/// passed, failed and skipped tests. <see cref="Round"/> is 0 for the build, n for <c>## Round &lt;n&gt;</c>.
/// A cell left empty by the builder is absent.
/// </summary>
internal sealed class TestCountsEntry
{
    public int Round { get; set; }

    public int? BeforePassed { get; set; }

    public int? BeforeFailed { get; set; }

    public int? BeforeSkipped { get; set; }

    public int? AfterPassed { get; set; }

    public int? AfterFailed { get; set; }

    public int? AfterSkipped { get; set; }
}

/// <summary>
/// One transition or human action of a job (table <c>job_events</c>). Append-only (§5): no API updates
/// or deletes one, and <see cref="JidotaDbContext"/> and the database both refuse it.
/// </summary>
internal sealed class JobEvent
{
    public long Id { get; set; }

    public required string JobId { get; set; }

    public DateTimeOffset Time { get; set; }

    public JobEventKind Kind { get; set; }

    /// <summary>Absent for the event that creates the job.</summary>
    public JobStage? FromStage { get; set; }

    public JobStage? ToStage { get; set; }

    /// <summary><c>jidota</c> for its own transitions; the origin of a human action otherwise.</summary>
    public required string Who { get; set; }

    /// <summary>The note of a rework, the cause of a needs-human…</summary>
    public string? Note { get; set; }
}

/// <summary>Stored as <c>transition</c> or <c>human-action</c>.</summary>
internal enum JobEventKind
{
    Transition,
    HumanAction,
}

/// <summary>One review round of a job (table <c>review_rounds</c>), with each reviewer's verdict.</summary>
internal sealed class ReviewRound
{
    public long Id { get; set; }

    public required string JobId { get; set; }

    /// <summary>The n of <c>round-&lt;n&gt;/</c>; one row per (job, number).</summary>
    public int Number { get; set; }

    /// <summary>A round opened by a human rework (<c>review-human.md</c>).</summary>
    public bool Human { get; set; }

    /// <summary>One entry per reviewer of the round, in a <c>jsonb</c> column.</summary>
    public List<ReviewerVerdict> Verdicts { get; set; } = [];
}

internal sealed class ReviewerVerdict
{
    /// <summary>The reviewer's name (<c>security</c>, <c>code</c>…).</summary>
    public required string Reviewer { get; set; }

    public Verdict Verdict { get; set; } = Verdict.Pending;
}

/// <summary>Stored as <c>pending</c>, <c>PASS</c>, <c>CHANGES</c>, <c>INVALID</c>: the words of the review files.</summary>
internal enum Verdict
{
    Pending,
    Pass,
    Changes,
    Invalid,
}

/// <summary>
/// One agent run, one <c>claude -p</c> process (table <c>agent_runs</c>). The row is created, status
/// <c>running</c>, before the process starts (Invariant 3); <c>Recording/</c> closes it (ticket 15).
/// </summary>
internal sealed class AgentRun
{
    public long Id { get; set; }

    public required string JobId { get; set; }

    /// <summary><c>builder</c>, <c>security-reviewer</c>, <c>approver</c>…</summary>
    public required string Agent { get; set; }

    public int Round { get; set; }

    /// <summary>Chosen by jidota before the process starts (<c>--session-id</c>), or the resumed one.</summary>
    public Guid SessionId { get; set; }

    /// <summary>From <c>system</c> / <c>init</c>; absent until that line arrives.</summary>
    public string? Model { get; set; }

    // Totals of the result message, or the per-turn usage summed when the run has none (§5).
    public long InputTokens { get; set; }

    public long OutputTokens { get; set; }

    public long CacheCreationTokens { get; set; }

    public long CacheReadTokens { get; set; }

    /// <summary>As reported by <c>result</c>; absent when the run has no <c>result</c>. Cumulated over the session on a <c>--resume</c> (§11).</summary>
    public decimal? TotalCostUsd { get; set; }

    public int? NumTurns { get; set; }

    public long? DurationMs { get; set; }

    public long? DurationApiMs { get; set; }

    /// <summary>Starting commit: the repository the run starts in.</summary>
    public required string StartRepository { get; set; }

    /// <summary>Starting commit: HEAD of the worktree.</summary>
    public required string StartHead { get; set; }

    /// <summary>Starting commit: clean (<c>true</c>) or dirty.</summary>
    public bool StartClean { get; set; }

    /// <summary>
    /// The run's number within its step (one agent in one round): 1 for the first, then + 1 for each restart
    /// (§7.1), send-back (an agent file missing or malformed) and run started again after a pause (ticket 23).
    /// </summary>
    public int Attempt { get; set; } = 1;

    public RunEndStatus EndStatus { get; set; } = RunEndStatus.Running;

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }
}

/// <summary>End status of a run (§5, §7.1), stored lower-case; <c>running</c> until it ends.</summary>
internal enum RunEndStatus
{
    Running,
    Finished,
    Timeout,
    Budget,
    Crashed,
    Cancelled,
    Quota,
    Auth,
    PermissionDenied,
}

/// <summary>One <c>tool_use</c> / <c>tool_result</c> pair of a run (table <c>tool_calls</c>), masked (Invariant 7).</summary>
internal sealed class ToolCall
{
    public long Id { get; set; }

    public long RunId { get; set; }

    /// <summary>Order of the call in its run (column <c>seq</c>: <c>order</c> is an SQL keyword).</summary>
    public int Order { get; set; }

    public required string ToolName { get; set; }

    /// <summary>The <c>input</c> of the <c>tool_use</c> block, masked JSON text.</summary>
    public required string Input { get; set; }

    /// <summary>The <c>tool_result</c> content, masked; absent until it arrives.</summary>
    public string? Result { get; set; }

    /// <summary>Success (<c>true</c>) or failure (<c>is_error</c>); absent until the result arrives.</summary>
    public bool? Succeeded { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? EndedAt { get; set; }
}

/// <summary>One masked <c>stream-json</c> line of a run (table <c>run_lines</c>), kept with no time limit.</summary>
internal sealed class RunLine
{
    public long RunId { get; set; }

    /// <summary>Order of the line in its run (column <c>seq</c>).</summary>
    public int Order { get; set; }

    public required string Line { get; set; }
}

/// <summary>A draft PR of a job (table <c>pull_requests</c>).</summary>
internal sealed class PullRequestRecord
{
    public long Id { get; set; }

    public required string JobId { get; set; }

    public PullRequestHost Host { get; set; }

    public int Number { get; set; }

    public required string Url { get; set; }

    public PullRequestState State { get; set; } = PullRequestState.Open;

    /// <summary><c>mergeCommit</c> (GitHub) or <c>lastMergeCommit</c> (ADO), once merged.</summary>
    public string? MergeCommit { get; set; }
}

/// <summary>Stored as <c>github</c> or <c>azure-devops</c>.</summary>
internal enum PullRequestHost
{
    GitHub,
    AzureDevOps,
}

/// <summary>
/// A <c>(scope)</c> work item of the job's spec (table <c>job_work_items</c>). Only its reference and
/// title are stored; its contents are never read (§1 non-goal).
/// </summary>
internal sealed class JobWorkItem
{
    public required string JobId { get; set; }

    /// <summary><see cref="Spec.Tracker.AzureDevOps"/> or <see cref="Spec.Tracker.GitHub"/>.</summary>
    public Tracker Tracker { get; set; }

    /// <summary>The work item number (ADO) or the issue URL (GitHub), as <see cref="SpecSource.Id"/>.</summary>
    public required string ItemId { get; set; }

    public string? Title { get; set; }
}
