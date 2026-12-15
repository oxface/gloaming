using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

// Only provided replay may replace inline state without appending facts, and only inside the
// rebuild's own save: the save guard accepts the replacement while that save runs.
internal static class RebuildSave
{
    private static readonly ConditionalWeakTable<DbContext, Write> Saving = [];

    internal static async Task SaveAsync(
        DbContext database,
        IEventStreamRecord header,
        IInlineStateRecord state,
        CancellationToken cancellationToken
    )
    {
        Saving.AddOrUpdate(database, new(header, state));
        try
        {
            await database.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            Saving.Remove(database);
        }
    }

    // Returns whether this save is a rebuild's own save, which replaces append validation.
    internal static bool Validate(DbContext database)
    {
        if (!Saving.TryGetValue(database, out var write))
            return false;

        EntityEntry[] entries = database.ChangeTracker.Entries().ToArray();
        if (
            entries.Length != 2
            || !entries.Any(entry => ReferenceEquals(entry.Entity, write.Header))
            || !entries.Any(entry => ReferenceEquals(entry.Entity, write.State))
        )
            throw new InvalidOperationException(
                "A rebuild save writes only its stream header and inline state."
            );

        return true;
    }

    private sealed record Write(IEventStreamRecord Header, IInlineStateRecord State);
}
