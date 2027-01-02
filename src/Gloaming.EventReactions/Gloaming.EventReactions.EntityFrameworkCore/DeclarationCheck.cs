using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.EventReactions.EntityFrameworkCore;

// The save coordinator runs only what the model declares, so it can't notice that the declaration of
// the registered reactions is missing. This interceptor does, on the options that the registration
// configures.
internal sealed class DeclarationCheck : SaveChangesInterceptor
{
    internal static readonly DeclarationCheck Instance = new();

    private DeclarationCheck() { }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result
    )
    {
        Verify(eventData.Context!);
        return result;
    }

    public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
        DbContextEventData eventData,
        InterceptionResult<int> result,
        CancellationToken cancellationToken = default
    )
    {
        Verify(eventData.Context!);
        return ValueTask.FromResult(result);
    }

    private static void Verify(DbContext context)
    {
        if (
            !context.Model.IsSaveCapabilityRequired(
                EventReactionServiceCollectionExtensions.CapabilityKey
            )
        )
            throw new InvalidOperationException(
                $"Event reactions are registered for {context.GetType().Name}, but its model doesn't declare them, so its saves would lose raised events: call HasEventReactions in its OnModelCreating."
            );
    }
}
