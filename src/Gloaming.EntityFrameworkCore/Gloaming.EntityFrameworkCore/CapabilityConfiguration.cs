using System.Runtime.CompilerServices;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore;

/// <summary>Selects preparation before change detection or validation before native saving.</summary>
public enum CapabilityPhase
{
    /// <summary>
    /// Runs selected preparation before the save coordinator's change-detection pass, which runs
    /// only when a Validate binding is selected and automatic detection is on.
    /// </summary>
    Prepare = 1,

    /// <summary>
    /// Checks the native proposal before EF executes the save: the detected one with automatic
    /// detection on, otherwise the states the tracker holds.
    /// </summary>
    Validate = 2,
}

/// <summary>
/// The save coordinator: declares the save capabilities a model requires, registers their
/// callbacks per context type, and installs the native EF interceptor that runs them.
/// </summary>
/// <remarks>
/// The save coordinator is Gloaming's installed integration with the consumer's
/// <c>SaveChanges</c>. It runs only on a context whose options call
/// <see cref="ConfigureGloamingCapabilities{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>, discovers nothing and fails closed: a
/// save of a model that declares a capability with no registration for that context throws
/// before any capability runs. It never begins, commits or rolls back a transaction.
/// </remarks>
public static class CapabilityConfiguration
{
    private const string Prefix = "Gloaming:Requires:";
    private const string RequiredAnnotation = "Gloaming:RequiredCapabilities";

    /// <summary>Declares a save capability the model requires.</summary>
    /// <param name="model">The model being built.</param>
    /// <param name="key">The capability's stable, feature-owned key.</param>
    /// <param name="registration">
    /// The service-collection call that registers the capability, such as
    /// <c>AddAuditValidation</c>. A save without that registration names it in its failure.
    /// </param>
    /// <returns>The same model builder.</returns>
    public static ModelBuilder RequireGloamingCapability(
        this ModelBuilder model,
        string key,
        string registration
    )
    {
        ArgumentNullException.ThrowIfNull(model);

        model.Model.RequireGloamingCapability(key, registration);
        return model;
    }

    /// <summary>Declares a save capability the model requires.</summary>
    /// <param name="model">The model being built.</param>
    /// <param name="key">The capability's stable, feature-owned key.</param>
    /// <param name="registration">
    /// The service-collection call that registers the capability, such as
    /// <c>AddAuditValidation</c>. A save without that registration names it in its failure.
    /// </param>
    public static void RequireGloamingCapability(
        this IMutableModel model,
        string key,
        string registration
    )
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(registration);

        model.SetAnnotation(Prefix + key, registration);
    }

    /// <summary>Returns whether the model declares the save capability.</summary>
    /// <param name="model">The context's model.</param>
    /// <param name="key">The capability's key.</param>
    /// <returns><see langword="true"/> when <see cref="RequireGloamingCapability(IMutableModel, string, string)"/> declared it.</returns>
    public static bool RequiresGloamingCapability(this IReadOnlyModel model, string key)
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return model.FindAnnotation(Prefix + key)?.Value is string;
    }

    /// <summary>Registers one context-typed preparation or validation callback.</summary>
    /// <remarks>The first registration of a key for a context wins; later calls with the same key are ignored, even when their phase or callbacks differ.</remarks>
    public static IServiceCollection TryAddGloamingCapability<TContext>(
        this IServiceCollection services,
        string key,
        CapabilityPhase phase,
        Action<IServiceProvider, TContext> execute,
        Func<IServiceProvider, TContext, CancellationToken, Task>? executeAsync = null
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentNullException.ThrowIfNull(execute);
        if (phase is not CapabilityPhase.Prepare and not CapabilityPhase.Validate)
            throw new ArgumentOutOfRangeException(nameof(phase));

        if (
            services.Any(service =>
                service.ImplementationInstance is Capability<TContext> existing
                && existing.Key == key
            )
        )
            return services;

        services.AddSingleton(
            new Capability<TContext>(
                key,
                phase,
                execute,
                executeAsync
                    ?? (
                        (provider, context, _) =>
                        {
                            execute(provider, context);
                            return Task.CompletedTask;
                        }
                    )
            )
        );
        return services;
    }

    /// <summary>Installs the save coordinator for the current scoped context.</summary>
    /// <remarks>
    /// Adds one native <c>SaveChanges</c> interceptor that runs the capabilities the context's
    /// model declares. Repeated installation is idempotent. It keeps each context lease's operation
    /// apart, so a factory or pool may share it. Capabilities run with <paramref name="provider"/>:
    /// call it from scoped <c>AddDbContext</c> configuration with that operation's provider when a
    /// capability resolves scoped services.
    /// </remarks>
    public static DbContextOptionsBuilder ConfigureGloamingCapabilities<TContext>(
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
    /// As <see cref="ConfigureGloamingCapabilities{TContext}(DbContextOptionsBuilder, IServiceProvider)"/>,
    /// for options built outside <c>AddDbContext</c>.
    /// </remarks>
    public static DbContextOptionsBuilder<TContext> ConfigureGloamingCapabilities<TContext>(
        this DbContextOptionsBuilder<TContext> options,
        IServiceProvider provider
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).ConfigureGloamingCapabilities<TContext>(provider);
        return options;
    }

    // The model's declarations, read once per model and cached on it as a runtime annotation.
    private static KeyValuePair<string, string>[] Required(IModel model) =>
        model.GetOrAddRuntimeAnnotationValue(
            RequiredAnnotation,
            static model =>
                model!
                    .GetAnnotations()
                    .Where(annotation =>
                        annotation.Name.StartsWith(Prefix, StringComparison.Ordinal)
                        && annotation.Value is string
                    )
                    .Select(annotation =>
                        KeyValuePair.Create(
                            annotation.Name[Prefix.Length..],
                            (string)annotation.Value!
                        )
                    )
                    .ToArray(),
            model
        );

    private sealed record Capability<TContext>(
        string Key,
        CapabilityPhase Phase,
        Action<IServiceProvider, TContext> Execute,
        Func<IServiceProvider, TContext, CancellationToken, Task> ExecuteAsync
    )
        where TContext : DbContext;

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
            var context = (TContext)eventData.Context!;
            var operation = Enter(context);
            try
            {
                var plan = Select(context, result);
                if (plan.Length == 0)
                    return result;

                var tracker = context.ChangeTracker;
                int validate = Array.FindIndex(plan, item =>
                    item.Phase == CapabilityPhase.Validate
                );
                int prepared = validate < 0 ? plan.Length : validate;
                for (int index = 0; index < prepared; index++)
                {
                    plan[index].Execute(provider, context);
                    operation.CheckHealthy();
                }

                if (prepared == plan.Length)
                    return result;

                bool autoDetect = Detect(tracker);
                try
                {
                    for (int index = prepared; index < plan.Length; index++)
                    {
                        plan[index].Execute(provider, context);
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
            var context = (TContext)eventData.Context!;
            var operation = Enter(context);
            try
            {
                var plan = Select(context, result);
                if (plan.Length == 0)
                    return result;

                var tracker = context.ChangeTracker;
                int validate = Array.FindIndex(plan, item =>
                    item.Phase == CapabilityPhase.Validate
                );
                int prepared = validate < 0 ? plan.Length : validate;
                for (int index = 0; index < prepared; index++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    await plan[index].ExecuteAsync(provider, context, cancellationToken);
                    operation.CheckHealthy();
                }

                if (prepared == plan.Length)
                    return result;

                bool autoDetect = Detect(tracker);
                try
                {
                    for (int index = prepared; index < plan.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await plan[index].ExecuteAsync(provider, context, cancellationToken);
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

        private Capability<TContext>[] Select(TContext context, InterceptionResult<int> result)
        {
            var model = context.Model;
            var required = Required(model);
            if (required.Length == 0)
                return [];

            if (result.HasResult)
                throw new InvalidOperationException(
                    "Suppressed saving cannot execute required Gloaming capabilities."
                );

            // Contexts saving concurrently may each build the plan; any one of them is the same.
            var plan = Volatile.Read(ref _plan);
            if (plan is not null && ReferenceEquals(plan.Model, model))
                return plan.Items;

            var available = provider.GetServices<Capability<TContext>>().ToArray();
            foreach (var (key, registration) in required)
            {
                if (!available.Any(capability => capability.Key == key))
                    throw new InvalidOperationException(
                        $"Register the '{key}' capability for {typeof(TContext).Name} with services.{registration}."
                    );
            }

            plan = new(
                model,
                available
                    .Where(capability => required.Any(item => item.Key == capability.Key))
                    .OrderBy(capability => capability.Phase)
                    .ToArray()
            );
            Volatile.Write(ref _plan, plan);
            return plan.Items;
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

        private sealed record Plan(IModel Model, Capability<TContext>[] Items);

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
