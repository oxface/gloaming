using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// Installs the save coordinator: the native EF interceptor that runs the save capabilities a model
/// requires.
/// </summary>
/// <remarks>
/// The save coordinator is Gloaming's installed integration with the consumer's
/// <c>SaveChanges</c>. Registering a capability installs it on the options that EF's dependency
/// injection builds for the context;
/// <see cref="UseGloamingSaveCoordinator{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>
/// installs it on options built elsewhere. It discovers nothing and fails closed: a save of a model
/// that declares a capability with no registration for that context throws before any capability
/// runs. It never begins, commits or rolls back a transaction.
/// </remarks>
public static class SaveCoordinatorDbContextOptionsBuilderExtensions
{
    /// <summary>
    /// Installs the save coordinator on options that no capability registration configures.
    /// </summary>
    /// <remarks>
    /// Options built by hand or in <c>OnConfiguring</c> need this call. For a context that EF's
    /// dependency injection configures, registering a capability makes it. Adds one native
    /// <c>SaveChanges</c> interceptor that runs the capabilities the context's model declares.
    /// Repeated installation is idempotent: the first one stays, in its place among the
    /// interceptors. It keeps each context lease's operation apart, so a factory or pool may share
    /// it. It resolves the registered <see cref="ISaveCapability{TContext}"/> services from
    /// <paramref name="provider"/>: pass the operation's provider when a capability is scoped.
    /// </remarks>
    public static DbContextOptionsBuilder UseGloamingSaveCoordinator<TContext>(
        this DbContextOptionsBuilder options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(provider);

        if (
            options
                .Options.FindExtension<CoreOptionsExtension>()
                ?.Interceptors?.Any(interceptor => interceptor is CapabilityInterceptor<TContext>)
            != true
        )
            options.AddInterceptors(new CapabilityInterceptor<TContext>(provider));

        return options;
    }

    /// <summary>Installs the save coordinator for the context these typed options build.</summary>
    /// <remarks>
    /// As <see cref="UseGloamingSaveCoordinator{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>,
    /// for options built outside <c>AddDbContext</c>.
    /// </remarks>
    public static DbContextOptionsBuilder<TContext> UseGloamingSaveCoordinator<TContext>(
        this DbContextOptionsBuilder<TContext> options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).UseGloamingSaveCoordinator<TContext>(provider);
        return options;
    }

    // One interceptor serves every context built from its options, so it keeps each context
    // lease's operation apart: a factory or pool shares the options of all its contexts.
    private sealed class CapabilityInterceptor<TContext>(IServiceProvider provider)
        : SaveChangesInterceptor
        where TContext : DbContext
    {
        private readonly ConditionalWeakTable<DbContext, Operation> _operations = new();
        private Plan? _plan;

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        )
        {
            var context = Saving(eventData);
            var operation = Enter(context);
            try
            {
                var plan = Select(context, result);
                foreach (var capability in plan.Prepare)
                {
                    capability.Run(context);
                    operation.CheckHealthy();
                }

                if (plan.Validate.Length == 0)
                    return result;

                var tracker = context.ChangeTracker;
                bool autoDetect = Detect(tracker);
                try
                {
                    foreach (var capability in plan.Validate)
                    {
                        capability.Run(context);
                        operation.CheckHealthy();
                    }
                }
                finally
                {
                    tracker.AutoDetectChangesEnabled = autoDetect;
                }

                return result;
            }
            finally
            {
                operation.Executing = false;
            }
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            var context = Saving(eventData);
            var operation = Enter(context);
            try
            {
                var plan = Select(context, result);
                foreach (var capability in plan.Prepare)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await capability.RunAsync(context, cancellationToken);
                    operation.CheckHealthy();
                }

                if (plan.Validate.Length == 0)
                    return result;

                var tracker = context.ChangeTracker;
                bool autoDetect = Detect(tracker);
                try
                {
                    foreach (var capability in plan.Validate)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await capability.RunAsync(context, cancellationToken);
                        operation.CheckHealthy();
                    }
                }
                finally
                {
                    tracker.AutoDetectChangesEnabled = autoDetect;
                }

                return result;
            }
            finally
            {
                operation.Executing = false;
            }
        }

        private static TContext Saving(DbContextEventData eventData) =>
            eventData.Context as TContext
            ?? throw new InvalidOperationException(
                $"Call {nameof(UseGloamingSaveCoordinator)}<{eventData.Context!.GetType().Name}> on the options of {eventData.Context.GetType().Name}, not {nameof(UseGloamingSaveCoordinator)}<{typeof(TContext).Name}>."
            );

        // With automatic detection on, the validators' one full scan: they then read the detected
        // proposal with detection suspended, so Entries() adds none, and EF's own pass runs after
        // the interceptor as usual. With it off, nothing is detected, as in native EF: validators
        // and the save see only the states already in the tracker, which the consumer or a
        // staging operation detected or set.
        private static bool Detect(ChangeTracker tracker)
        {
            if (!tracker.AutoDetectChangesEnabled)
                return false;

            tracker.DetectChanges();
            tracker.AutoDetectChangesEnabled = false;
            return true;
        }

        private Plan Select(TContext context, InterceptionResult<int> result)
        {
            var model = context.Model;
            var required = model.RequiredSaveCapabilities();
            if (required.Length == 0)
                return new(model, [], []);

            if (result.HasResult)
                throw new InvalidOperationException(
                    "Suppressed saving cannot execute required Gloaming capabilities."
                );

            // Contexts saving concurrently may each build the plan; any one of them is the same.
            var plan = Volatile.Read(ref _plan);
            if (plan is not null && ReferenceEquals(plan.Model, model))
                return plan;

            var available = provider.GetServices<ISaveCapability<TContext>>().ToArray();
            foreach (var capability in available)
            {
                if (
                    string.IsNullOrWhiteSpace(capability.Key)
                    || capability.Phase
                        is not (SaveCapabilityPhase.Prepare or SaveCapabilityPhase.Validate)
                )
                    throw new InvalidOperationException(
                        $"Give the {capability.GetType().Name} capability for {typeof(TContext).Name} a nonblank key and a defined phase."
                    );

                if (
                    available.Count(other =>
                        string.Equals(other.Key, capability.Key, StringComparison.Ordinal)
                    ) > 1
                )
                    throw new InvalidOperationException(
                        $"Register one capability with the '{capability.Key}' key for {typeof(TContext).Name}."
                    );
            }

            foreach (var (key, registration) in required)
            {
                if (!available.Any(capability => capability.Key == key))
                    throw new InvalidOperationException(
                        $"Register the '{key}' capability for {typeof(TContext).Name} with services.{registration}."
                    );
            }

            var selected = available
                .Where(capability => required.Any(item => item.Key == capability.Key))
                .ToLookup(capability => capability.Phase);
            plan = new(
                model,
                [.. selected[SaveCapabilityPhase.Prepare]],
                [.. selected[SaveCapabilityPhase.Validate]]
            );
            Volatile.Write(ref _plan, plan);
            return plan;
        }

        // A pooled instance starts each lease with a new operation. A save that enters while the
        // save coordinator runs for the same lease is nested: it fails, and so do the outer save
        // and every later save of the lease, even when a capability swallowed the nested failure.
        // Any other failure leaves the operation reusable, as in native EF; a capability that
        // keeps state guards it itself.
        private Operation Enter(DbContext context)
        {
            int lease = context.ContextId.Lease;
            if (!_operations.TryGetValue(context, out var operation) || operation.Lease != lease)
            {
                operation = new Operation(lease);
                _operations.AddOrUpdate(context, operation);
            }

            if (operation.Executing || operation.Failed)
            {
                operation.Failed = true;
                throw new InvalidOperationException(
                    "Nested saving during a capability is unsupported."
                );
            }

            operation.Executing = true;
            return operation;
        }

        // The capabilities the model declares, by phase, in registration order.
        private sealed record Plan(
            IModel Model,
            ISaveCapability<TContext>[] Prepare,
            ISaveCapability<TContext>[] Validate
        );

        private sealed class Operation(int lease)
        {
            internal int Lease { get; } = lease;
            internal bool Executing { get; set; }
            internal bool Failed { get; set; }

            internal void CheckHealthy()
            {
                if (Failed)
                    throw new InvalidOperationException(
                        "A nested save invalidated the capability operation."
                    );
            }
        }
    }
}
