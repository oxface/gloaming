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
    /// <summary>Runs selected preparation before the shared change-detection pass.</summary>
    Prepare = 1,

    /// <summary>Checks the detected native proposal before EF executes the save.</summary>
    Validate = 2,
}

/// <summary>
/// The save coordinator: declares the save capabilities a model requires, registers their
/// callbacks per context type, and installs the native EF interceptor that runs them.
/// </summary>
/// <remarks>
/// The save coordinator is the one place where Gloaming takes part in the consumer's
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
    /// model declares. Repeated installation is idempotent. Call it from scoped
    /// <c>AddDbContext</c> configuration with that operation's provider.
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
    /// for options built outside <c>AddDbContext</c>. Each context needs its own options: the
    /// coordinator holds the state of one context's operation.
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

    private sealed class CapabilityInterceptor<TContext>(IServiceProvider provider)
        : SaveChangesInterceptor
        where TContext : DbContext
    {
        private IModel? _model;
        private Capability<TContext>[] _plan = [];
        private bool _executing;
        private bool _failed;

        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        )
        {
            Enter();
            try
            {
                var context = (TContext)eventData.Context!;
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
                    CheckHealthy();
                }

                bool autoDetect = Detect(tracker);
                try
                {
                    for (int index = prepared; index < plan.Length; index++)
                    {
                        plan[index].Execute(provider, context);
                        CheckHealthy();
                    }
                }
                finally
                {
                    tracker.AutoDetectChangesEnabled = autoDetect;
                }

                return result;
            }
            catch
            {
                _failed = true;
                throw;
            }
            finally
            {
                _executing = false;
            }
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            Enter();
            try
            {
                var context = (TContext)eventData.Context!;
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
                    CheckHealthy();
                }

                bool autoDetect = Detect(tracker);
                try
                {
                    for (int index = prepared; index < plan.Length; index++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        await plan[index].ExecuteAsync(provider, context, cancellationToken);
                        CheckHealthy();
                    }
                }
                finally
                {
                    tracker.AutoDetectChangesEnabled = autoDetect;
                }

                return result;
            }
            catch
            {
                _failed = true;
                throw;
            }
            finally
            {
                _executing = false;
            }
        }

        // One full scan for every validator: they inspect the detected proposal with automatic
        // detection suspended, and EF's own pass runs after the interceptor as usual.
        private static bool Detect(ChangeTracker tracker)
        {
            bool autoDetect = tracker.AutoDetectChangesEnabled;
            tracker.DetectChanges();
            tracker.AutoDetectChangesEnabled = false;
            return autoDetect;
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

            if (ReferenceEquals(_model, model))
                return _plan;

            var available = provider.GetServices<Capability<TContext>>().ToArray();
            foreach (var (key, registration) in required)
            {
                if (!available.Any(capability => capability.Key == key))
                    throw new InvalidOperationException(
                        $"Register the '{key}' capability for {typeof(TContext).Name} with services.{registration}."
                    );
            }

            _plan = available
                .Where(capability => required.Any(item => item.Key == capability.Key))
                .OrderBy(capability => capability.Phase)
                .ToArray();
            _model = model;
            return _plan;
        }

        private void Enter()
        {
            if (_executing || _failed)
            {
                _failed = true;
                throw new InvalidOperationException(
                    "Discard a failed capability operation; nested saving is unsupported."
                );
            }

            _executing = true;
        }

        private void CheckHealthy()
        {
            if (_failed)
                throw new InvalidOperationException(
                    "A nested save invalidated the capability operation."
                );
        }
    }
}
