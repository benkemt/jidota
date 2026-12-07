using Jidota.Agents;
using Jidota.Data;
using Microsoft.EntityFrameworkCore;

namespace Jidota.Jobs;

/// <summary>What a job does after a review round (the <c>next</c> of <c>round_cmd</c>).</summary>
internal enum RoundNext
{
    /// <summary>A file is missing: the reviewer that returned without it is sent back once.</summary>
    Wait,

    /// <summary>A file is malformed: its reviewer is sent back once.</summary>
    Resend,

    Approve,
    Rework,
    NeedsHuman,
}

/// <summary>The files of <c>round-&lt;n&gt;/</c>, as read: a human round, and the first line of each expected file.</summary>
/// <param name="Files">Per expected name (<c>human</c>, or each reviewer), in order.</param>
internal sealed record RoundFiles(int Round, bool Human, IReadOnlyList<(string Name, ReviewVerdict Verdict)> Files);

/// <summary>The decision on one round, and what it stores in <c>review_rounds</c>.</summary>
/// <param name="Verdicts">Per expected name: <c>pending</c> (missing), <c>PASS</c>, <c>CHANGES</c>, <c>INVALID</c>.</param>
/// <param name="Missing">Reviewers whose file is missing, to send back.</param>
/// <param name="Invalid">Reviewers whose first line is malformed, to send back.</param>
/// <param name="Reason">The needs-human reason; <c>null</c> otherwise.</param>
internal sealed record RoundOutcome(
    int Round,
    bool Human,
    IReadOnlyList<ReviewerVerdict> Verdicts,
    IReadOnlyList<string> Missing,
    IReadOnlyList<string> Invalid,
    int ReworkRoundsSpent,
    int MaxReworkRounds,
    RoundNext Next,
    string? Reason);

/// <summary>A file an agent left missing or malformed.</summary>
internal enum FileProblem
{
    Missing,
    Malformed,
}

/// <summary>The rule "sent back once" for an agent file: send the agent back, or a needs-human reason.</summary>
/// <param name="NeedsHumanReason"><c>null</c>: send the agent back; otherwise the job goes to needs-human with it.</param>
internal sealed record SendBack(string Agent, string File, FileProblem Problem, string? NeedsHumanReason)
{
    public bool ToNeedsHuman => NeedsHumanReason is not null;
}

/// <summary>
/// The review round rules (ARCHITECTURE.md §4 review(n), human rework; §7.1; §8.3; ticket 20), ported from
/// <c>round_cmd</c> of <c>factory.py</c>. <see cref="Decide"/> is a pure function of the round's files, the
/// configuration, the earlier rounds and the agents already sent back; the loop (ticket 23) reads the files
/// (<see cref="Read"/>), runs the agents and stores the round (<see cref="StoreAsync"/>).
/// </summary>
internal static class RoundRules
{
    /// <summary>The needs-human reason when the rework rounds are spent.</summary>
    public static string StillChanges(int maxReworkRounds) => $"still CHANGES after {maxReworkRounds} rework rounds";

    /// <summary>The needs-human reason of an agent that failed its file again: <c>&lt;agent&gt;: malformed &lt;file&gt;</c>.</summary>
    public static string FileFailedTwice(string agent, string file, FileProblem problem) =>
        $"{agent}: {(problem == FileProblem.Missing ? "missing" : "malformed")} {file}";

    /// <summary>
    /// The name of a job file in reasons, as the agent files and ticket 19 write it: <c>build.md</c>,
    /// <c>round-&lt;n&gt;/review-&lt;name&gt;.md</c>, <c>decision.md</c>.
    /// </summary>
    public static string ReviewFileName(int round, string name) => $"round-{round}/review-{name}.md";

    /// <summary>
    /// The files of <c>round-&lt;n&gt;/</c>: <c>review-human.md</c> alone when it exists (a human round), otherwise
    /// <c>review-&lt;name&gt;.md</c> of each configured reviewer.
    /// </summary>
    public static RoundFiles Read(string jobFolder, int round, IReadOnlyList<string> reviewers)
    {
        var human = File.Exists(JobFiles.ReviewFile(jobFolder, round, JobFiles.HumanReviewer));
        IReadOnlyList<string> expected = human ? [JobFiles.HumanReviewer] : reviewers;
        return new RoundFiles(round, human, [.. expected.Select(name => (name, JobFiles.ReadReview(jobFolder, round, name)))]);
    }

    /// <summary>
    /// Decides the round. <paramref name="earlierRounds"/> are the rounds stored before it (any order);
    /// <paramref name="sentBack"/> names the reviewers already sent back once for their file in this round.
    /// </summary>
    public static RoundOutcome Decide(
        RoundFiles files,
        int maxReworkRounds,
        IEnumerable<ReviewRound> earlierRounds,
        IReadOnlySet<string> sentBack)
    {
        var verdicts = files.Files.Select(f => new ReviewerVerdict
        {
            Reviewer = f.Name,
            Verdict = f.Verdict switch
            {
                ReviewVerdict.Missing => Verdict.Pending,
                ReviewVerdict.Pass => Verdict.Pass,
                ReviewVerdict.Changes => Verdict.Changes,
                _ => Verdict.Invalid,
            },
        }).ToList();
        var missing = verdicts.Where(v => v.Verdict == Verdict.Pending).Select(v => v.Reviewer).ToList();
        var invalid = verdicts.Where(v => v.Verdict == Verdict.Invalid).Select(v => v.Reviewer).ToList();

        // Rework rounds spent since the last human round: a human rework resets the count.
        var spent = 0;
        foreach (var previous in earlierRounds.Where(r => r.Number < files.Round).OrderByDescending(r => r.Number))
        {
            if (previous.Human)
                break;
            if (previous.Verdicts.Any(v => v.Verdict == Verdict.Changes))
                spent++;
        }

        var changes = verdicts.Any(v => v.Verdict == Verdict.Changes);
        RoundNext next;
        string? reason = null;
        // A reviewer sent back once that fails again ends the job's loop: the second try is the last.
        if (verdicts.FirstOrDefault(v => v.Verdict is Verdict.Pending or Verdict.Invalid && sentBack.Contains(v.Reviewer)) is { } again)
        {
            next = RoundNext.NeedsHuman;
            reason = FileFailedTwice(ReviewerAgent(again.Reviewer), ReviewFileName(files.Round, again.Reviewer),
                again.Verdict == Verdict.Pending ? FileProblem.Missing : FileProblem.Malformed);
        }
        else if (missing.Count > 0)
            next = RoundNext.Wait;
        else if (invalid.Count > 0)
            next = RoundNext.Resend;
        else if (!changes)
            next = RoundNext.Approve;
        else if (files.Human || spent < maxReworkRounds)
            next = RoundNext.Rework;
        else
        {
            next = RoundNext.NeedsHuman;
            reason = StillChanges(maxReworkRounds);
        }

        return new RoundOutcome(files.Round, files.Human, verdicts, missing, invalid, spent, maxReworkRounds, next, reason);
    }

    /// <summary>
    /// The rule for any agent file (<c>build.md</c>, a review, <c>decision.md</c>): an agent that left its file
    /// missing or malformed is sent back once; failing again sends the job to needs-human (§7.1).
    /// </summary>
    public static SendBack SendBackOnce(string agent, string file, FileProblem problem, bool alreadySentBack) =>
        new(agent, file, problem, alreadySentBack ? FileFailedTwice(agent, file, problem) : null);

    /// <summary>The problem of <c>build.md</c>, or <c>null</c> when its first line is valid.</summary>
    public static FileProblem? ProblemOf(BuildStatus status) => status switch
    {
        BuildStatus.Missing => FileProblem.Missing,
        BuildStatus.Malformed => FileProblem.Malformed,
        _ => null,
    };

    /// <summary>The problem of <c>decision.md</c>, or <c>null</c> when its first line is valid.</summary>
    public static FileProblem? ProblemOf(ApproverDecision decision) => decision switch
    {
        ApproverDecision.Missing => FileProblem.Missing,
        ApproverDecision.Malformed => FileProblem.Malformed,
        _ => null,
    };

    /// <summary>The agent of reviewer <c>&lt;name&gt;</c>; <c>human</c> stays <c>human</c>.</summary>
    public static string ReviewerAgent(string name) =>
        name == JobFiles.HumanReviewer ? name : AgentStep.Review.AgentOf(name);

    /// <summary>
    /// Stores the verdicts of the round in <c>review_rounds</c> (one row per job and round, ticket 11): created at
    /// the first decision, replaced at the next ones (a reviewer sent back). Saved with the caller's unit of work,
    /// so the round and the transition it decides are committed together (§5 Integrity).
    /// </summary>
    public static async Task StoreAsync(JidotaDbContext db, string jobId, RoundOutcome outcome, CancellationToken cancellationToken = default)
    {
        var row = await db.ReviewRounds.SingleOrDefaultAsync(r => r.JobId == jobId && r.Number == outcome.Round, cancellationToken).ConfigureAwait(false);
        if (row is null)
        {
            row = new ReviewRound { JobId = jobId, Number = outcome.Round };
            db.ReviewRounds.Add(row);
        }

        row.Human = outcome.Human;
        row.Verdicts = [.. outcome.Verdicts.Select(v => new ReviewerVerdict { Reviewer = v.Reviewer, Verdict = v.Verdict })];
        await db.SaveChangesAsync(cancellationToken).ConfigureAwait(false);
    }
}
