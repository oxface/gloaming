using Gloaming.EventReactions;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.EventReactions.ReactionFacts;

namespace Gloaming.ArchitectureTests;

public sealed class EventReactionBoundaryTests
{
    [Fact]
    public void EventReactionsCore_InItsCompiledReferences_NamesOnlyTheRuntime()
    {
        Assert.All(typeof(PendingEvents).Assembly.GetReferencedAssemblies(), reference =>
            Assert.StartsWith("System.", reference.Name!, StringComparison.Ordinal)
        );
    }

    [Fact]
    public void EventReactionsEfPackage_InItsCompiledReferences_NamesOnlyTheRuntimeCoreSaveCoordinatorEfAndDi()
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

    // The reaction tests raise and handle these facts, so a fact needs no marker, base type or
    // infrastructure dependency: the model assembly references only the runtime.
    [Fact]
    public void ReactionEventModel_InItsProjectAndAssembly_HasNoDependencyButTheRuntime()
    {
        var declaration = RepositoryProjects.Load(
            "src/Gloaming.EventReactions/tests/Fixtures/ReactionFacts/ReactionFacts.Proof.csproj"
        );
        Assert.Empty(declaration.Projects);
        Assert.Empty(declaration.Packages);
        Assert.Empty(declaration.Frameworks);
        Assert.All(typeof(OrderSubmitted).Assembly.GetReferencedAssemblies(), reference =>
            Assert.StartsWith("System.", reference.Name!, StringComparison.Ordinal)
        );
    }
}
