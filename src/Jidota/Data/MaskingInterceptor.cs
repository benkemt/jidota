using Jidota.Recording;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Jidota.Data;

/// <summary>
/// Masks every text of every row before it is written (ticket 14, Invariants 7 and 11): raw lines, tool
/// calls, job files copied into a job, notes, reasons — whatever writes them. Added to every context
/// <see cref="JidotaDatabase"/> creates, so no code path can write a row without it.
/// </summary>
/// <remarks>
/// Keys and foreign keys are left alone: they are ids jidota builds itself (job id, run id), never a
/// secret, and a key cannot change once a row is tracked. Plain SQL goes around it: jidota writes rows
/// with <c>SaveChanges</c> only.
/// </remarks>
internal sealed class MaskingInterceptor(ISecretMasker masker) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result)
    {
        Mask(eventData.Context);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result,
        CancellationToken cancellationToken = default)
    {
        Mask(eventData.Context);
        return ValueTask.FromResult(result);
    }

    private void Mask(DbContext? context)
    {
        if (context is null)
            return;
        // Entries() detects the changes first; owned JSON parts (commits, verdicts…) are entries of their own.
        foreach (var entry in context.ChangeTracker.Entries())
        {
            if (entry.State is not (EntityState.Added or EntityState.Modified))
                continue;
            foreach (var property in entry.Properties)
            {
                if (property.Metadata.IsKey() || property.Metadata.IsForeignKey())
                    continue;
                switch (property.CurrentValue)
                {
                    case string text when masker.Mask(text) is var masked && masked != text:
                        property.CurrentValue = masked;
                        break;
                    case List<string> texts when texts.Select(masker.Mask).ToList() is var maskedTexts && !maskedTexts.SequenceEqual(texts):
                        // A new list, so the change is seen.
                        property.CurrentValue = maskedTexts;
                        break;
                }
            }
        }
    }
}
