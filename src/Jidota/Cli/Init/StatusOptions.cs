using Jidota.Hosts;

namespace Jidota.Cli.Init;

/// <summary>
/// The Status options <c>jidota init</c> adds to the Project (ARCHITECTURE.md §4, ticket 13). The Project
/// has today Todo, Ready, In Progress and Done; jidota also writes In Review (draft PR open) and Needs
/// human (blocked, escalated, out of rework rounds…). Options are matched by exact name, as the Status
/// writer finds them (ticket 21).
/// </summary>
internal static class StatusOptions
{
    // The names the Status writer uses (ticket 21): one definition, so init adds exactly what is written.
    public const string InProgress = Jobs.ProjectStatus.InProgress;
    public const string InReview = Jobs.ProjectStatus.InReview;
    public const string NeedsHuman = Jobs.ProjectStatus.NeedsHuman;

    /// <summary>
    /// What a new option gets. GitHub requires a color and a description for every option, and neither the
    /// ticket nor the architecture gives one: blue for a PR waiting for review and red for a job waiting for
    /// a human, so the second stands out on the board; the description says who moves the item there.
    /// </summary>
    internal static readonly IReadOnlyList<SingleSelectOption> Added =
    [
        new(null, InReview, "BLUE", "Draft pull request open, waiting for a human review (set by jidota)"),
        new(null, NeedsHuman, "RED", "The job waits for a human action: approve, rework or cancel (set by jidota)"),
    ];

    /// <summary>
    /// The full list to send when In Review or Needs human is missing; <c>null</c> when both are there and
    /// nothing is to be sent. Every existing option is kept exactly as it is, with its id, name, color and
    /// description, and in its order: an option is never removed or renamed, and an option sent without
    /// its id would clear the Status of every item set to it.
    /// </summary>
    /// <remarks>
    /// The missing options go right after In Progress, where they come in the flow of a job, so the board
    /// columns read Todo, Ready, In Progress, In Review, Needs human, Done (after the one of the two already
    /// there, if any); at the end when there is none of them.
    /// </remarks>
    public static IReadOnlyList<SingleSelectOption>? WithJidotaOptions(IReadOnlyList<SingleSelectOption> existing)
    {
        var missing = Added.Where(a => !existing.Any(o => o.Name == a.Name)).ToList();
        if (missing.Count == 0)
            return null;

        // After In Progress, or after the one of the two already there.
        var options = existing.ToList();
        var anchor = options.FindLastIndex(o => o.Name is InProgress or InReview or NeedsHuman);
        options.InsertRange(anchor < 0 ? options.Count : anchor + 1, missing);
        return options;
    }
}
