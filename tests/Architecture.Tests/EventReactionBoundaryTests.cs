using Gloaming.EventReactions;
using Gloaming.EventReactions.EntityFrameworkCore;

namespace Gloaming.ArchitectureTests;

public sealed class EventReactionBoundaryTests
{
    [Fact]
    public void CoreReferencesOnlyTheRuntime()
    {
        Assert.All(typeof(PendingEvents).Assembly.GetReferencedAssemblies(), reference =>
            Assert.StartsWith("System.", reference.Name!, StringComparison.Ordinal)
        );
    }

    [Fact]
    public void EfAdapterReferencesOnlyCoreSharedSavingAndNativeEf()
    {
        Assert.All(
            typeof(EventReactionServiceCollectionExtensions).Assembly.GetReferencedAssemblies(),
            reference =>
                Assert.True(
                    reference.Name is "Gloaming.EventReactions" or "Gloaming.EntityFrameworkCore"
                        || reference.Name!.StartsWith("System.", StringComparison.Ordinal)
                        || reference.Name.StartsWith(
                            "Microsoft.Extensions.DependencyInjection",
                            StringComparison.Ordinal
                        )
                        || reference.Name.StartsWith(
                            "Microsoft.EntityFrameworkCore",
                            StringComparison.Ordinal
                        ),
                    reference.Name
                )
        );
    }
}
