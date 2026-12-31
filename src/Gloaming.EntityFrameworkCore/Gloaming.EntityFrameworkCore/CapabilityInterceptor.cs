using System.Runtime.CompilerServices;
using Gloaming.AdoNet.StorageAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore;

// One interceptor serves every context built from its options, so it keeps each context
// lease's operation apart: a factory or pool shares the options of all its contexts.
internal sealed class CapabilityInterceptor<TContext>(IServiceProvider provider)
    : SaveChangesInterceptor,
        ISaveCoordinator
    where TContext : DbContext
{
    private readonly ConditionalWeakTable<DbContext, Operation> _operations = new();
    private Plan? _plan;

    public IReadOnlyList<string> FindMissing(DbContext context)
    {
        var model = Saving(context).Model;
        var required = model.RequiredSaveCapabilities();
        if (required.Length == 0)
            return [];

        Select(model, required, out var missing);
        return missing;
    }

    public override InterceptionResult<int> SavingChanges(
        DbContextEventData eventData,
        InterceptionResult<int> result
    )
    {
        var context = Saving(eventData.Context!);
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
        var context = Saving(eventData.Context!);
        var operation = Enter(context);
        try
        {
            var plan = Select(context, result);
            foreach (var capability in plan.Prepare)
            {
                cancellationToken.ThrowIfCancellationRequested();

                await RunAsync(capability, context, cancellationToken);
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

                    await RunAsync(capability, context, cancellationToken);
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

    // A capability is consumer code too, such as an event reaction that queries the database.
    private static Task RunAsync(
        ISaveCapability<TContext> capability,
        TContext context,
        CancellationToken cancellationToken
    )
    {
        return DatabaseCancellation.AwaitAndTranslateAsync(StartAsync(), cancellationToken);

        async Task StartAsync() => await capability.RunAsync(context, cancellationToken);
    }

    private static TContext Saving(DbContext context) =>
        context as TContext
        ?? throw new InvalidOperationException(
            $"Call {nameof(SaveCoordinatorDbContextOptionsBuilderExtensions.UseGloamingSaveCoordinator)}<{context.GetType().Name}> on the options of {context.GetType().Name}, not {nameof(SaveCoordinatorDbContextOptionsBuilderExtensions.UseGloamingSaveCoordinator)}<{typeof(TContext).Name}>."
        );

    // With automatic detection on, detect once here and suspend it for the validators, so that
    // their Entries() calls scan no further; EF's own pass follows the interceptor. With it off,
    // detect nothing, as EF does: validators and save see the states already tracked.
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

        return Select(model, required, out var missing)
            ?? throw new InvalidOperationException(missing[0]);
    }

    // Returns null when a declared capability has no registration, with one line for each of them.
    private Plan? Select(
        IModel model,
        KeyValuePair<string, string>[] required,
        out IReadOnlyList<string> missing
    )
    {
        missing = [];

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

        missing =
        [
            .. required
                .Where(item => !available.Any(capability => capability.Key == item.Key))
                .Select(item => item.DescribeMissing(typeof(TContext))),
        ];
        if (missing.Count > 0)
            return null;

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
    // Any other failure leaves the operation reusable, as in EF; a capability that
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
