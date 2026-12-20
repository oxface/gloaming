using Gloaming.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Workflows.EntityFrameworkCore;

/// <summary>Registers the save guard for this capability with the save coordinator.</summary>
public static class WorkflowCapabilityRegistration
{
    /// <summary>Registers validation for one context; configuration and worker activation remain explicit.</summary>
    public static IServiceCollection AddWorkflowValidation<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext =>
        services.TryAddGloamingCapability<TContext, WorkflowGuard<TContext>>();

    private sealed class WorkflowGuard<TContext> : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => "workflows";

        public CapabilityPhase Phase => CapabilityPhase.Validate;

        public void Run(TContext context) => context.ValidateWorkflowChanges();

        public Task RunAsync(TContext context, CancellationToken cancellationToken) =>
            WorkflowSaveChangesExtensions.ValidateWorkflowChangesAsync(context, cancellationToken);
    }
}
