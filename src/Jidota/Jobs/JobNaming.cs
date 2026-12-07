using System.Text.RegularExpressions;

namespace Jidota.Jobs;

/// <summary>
/// The names of a job, ported from <c>factory.py</c> (<c>slugify</c>, <c>Ticket.subject</c>,
/// <c>new_job</c>) so the scheduler and the PR stage share one implementation (ARCHITECTURE.md §5).
/// </summary>
internal static partial class JobNaming
{
    private static readonly HashSet<string> StopWords =
        ["a", "an", "the", "and", "or", "of", "on", "in", "to", "for", "from", "with", "by", "at", "is"];

    [GeneratedRegex("[a-z0-9]+")]
    private static partial Regex Word();

    [GeneratedRegex(@"^T\d+$")]
    private static partial Regex TicketId();

    [GeneratedRegex("^[a-z0-9-]+$")]
    private static partial Regex SafeJobId();

    /// <summary>The commit subject, also the PR title: <c>T&lt;n&gt; - &lt;ticket title&gt; (&lt;key&gt;)</c>.</summary>
    public static string CommitSubject(string ticketId, string title, string key) => $"{ticketId} - {title} ({key})";

    /// <summary>
    /// The key of a ticket in its commit subject: its <c>key</c> (<c>#&lt;n&gt;</c>, ticket 38), or, for a ticket
    /// published without one, the issue reference of its URL.
    /// </summary>
    public static string TicketKey(string? key, string ticketUrl) => key ?? "#" + ticketUrl.TrimEnd('/').Split('/')[^1];

    /// <summary>The commit subject of a job, as <c>spec.md</c> gives it to the builder: also the title of its PR.</summary>
    public static string CommitSubject(Data.Job job) => CommitSubject(job.TicketId, job.Title, TicketKey(job.Key, job.TicketUrl));

    /// <summary>
    /// Words <c>[a-z0-9]+</c> of the lower-cased title without stop words, the first four joined by
    /// <c>-</c>, at most 40 characters, <c>ticket</c> when empty.
    /// </summary>
    public static string Slug(string title)
    {
        var words = Word().Matches(title.ToLowerInvariant())
            .Select(m => m.Value)
            .Where(w => !StopWords.Contains(w))
            .Take(4);
        var slug = string.Join('-', words);
        slug = slug[..Math.Min(slug.Length, 40)].Trim('-');
        return slug.Length > 0 ? slug : "ticket";
    }

    /// <summary>
    /// <c>&lt;seq&gt;-&lt;ticket id lower-cased&gt;-&lt;slug&gt;</c>, <c>seq</c> on three digits (more past 999,
    /// as Python's <c>{seq:03d}</c>). The sequence is one across all repositories (ticket 11). The
    /// result holds only <c>[a-z0-9-]</c>, so it is safe as a folder name (§9.2): an id that is not
    /// <c>T&lt;n&gt;</c> is refused rather than put in a path.
    /// </summary>
    public static string JobId(int seq, string ticketId, string title)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(seq);
        if (!TicketId().IsMatch(ticketId))
            throw new ArgumentException($"A ticket id is T<n>, not '{ticketId}'.", nameof(ticketId));

        var jobId = $"{seq:D3}-{ticketId.ToLowerInvariant()}-{Slug(title)}";
        // Holds by construction; checked because the id becomes a folder and a branch name.
        if (!SafeJobId().IsMatch(jobId))
            throw new InvalidOperationException($"Job id '{jobId}' holds a character outside [a-z0-9-].");
        return jobId;
    }

    [GeneratedRegex(@"^\d{3,}-t\d+-[a-z0-9-]+$")]
    private static partial Regex JobIdShape();

    /// <summary>
    /// Whether <paramref name="jobId"/> has the shape <see cref="JobId"/> gives. The git host checks it
    /// before the id becomes a worktree folder or the pushed branch (ticket 08).
    /// </summary>
    public static bool IsJobId(string jobId) => JobIdShape().IsMatch(jobId);

    /// <summary>The job branch, the only one jidota pushes (Invariant 2).</summary>
    public static string Branch(string jobId) => $"factory/{jobId}";
}
