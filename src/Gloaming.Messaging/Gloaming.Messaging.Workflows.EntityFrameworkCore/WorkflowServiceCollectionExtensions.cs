using Gloaming.Messaging.Workflows;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

/// <summary>Typed, module-specific dependency registration without a shared untyped DbContext.</summary>
public static class WorkflowServiceCollectionExtensions
{
    /// <summary>
    /// Register the scoped runner for a built definition, which every scope's runner shares. The
    /// definition's methods can therefore run concurrently in several scopes and must not capture
    /// scoped services. The owning typed outbox and context remain consumer registrations.
    /// </summary>
    public static IServiceCollection AddWorkflow<TContext, TStart, TState>(
        this IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    )
        where TContext : DbContext
        where TStart : class
        where TState : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(definition);

        services.AddScoped<IWorkflow<TStart, TState>>(provider => new EfWorkflow<
            TContext,
            TStart,
            TState
        >(
            provider.GetRequiredService<TContext>(),
            provider.GetRequiredService<IOutbox<TContext>>(),
            definition
        ));
        return services;
    }
}
