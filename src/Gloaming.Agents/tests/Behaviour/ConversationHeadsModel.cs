using Gloaming.Conversations.EntityFrameworkCore;
using Gloaming.Samples.AgentPersistenceDemo;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Agents.Behaviour;

// The sample's context as an application maps it that removes old entries. The sample removes none,
// so its own model has no heads. EF keeps the two models apart, because the replaced service gives
// these options an internal service provider of their own.
public sealed class ConversationHeadsModel(ModelCustomizerDependencies dependencies)
    : RelationalModelCustomizer(dependencies)
{
    public static DbContextOptions<DemoContext> Options(
        TestDatabase provider,
        string connection,
        params IInterceptor[] interceptors
    ) =>
        DemoContext.Options(
            options =>
                provider
                    .Use(options, connection)
                    .ReplaceService<IModelCustomizer, ConversationHeadsModel>(),
            interceptors
        );

    public override void Customize(ModelBuilder modelBuilder, DbContext context)
    {
        base.Customize(modelBuilder, context);
        modelBuilder.ConfigureConversationHeads("documents");
    }
}
