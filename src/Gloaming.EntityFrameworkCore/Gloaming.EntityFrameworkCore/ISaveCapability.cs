using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// One save capability of a context type: the preparation or validation that the save coordinator
/// runs when the context's model declares <see cref="Key"/>.
/// </summary>
/// <typeparam name="TContext">The saving context type.</typeparam>
/// <remarks>
/// Register an implementation with
/// <see cref="SaveCapabilityServiceCollectionExtensions.AddSaveCapability{TContext, TCapability}(Microsoft.Extensions.DependencyInjection.IServiceCollection, Microsoft.Extensions.DependencyInjection.ServiceLifetime)"/>.
/// The coordinator resolves the registered capabilities from the provider its context's options were
/// built with, once per model, and keeps them for later saves of contexts built from the same
/// options. A capability that keeps per-operation state therefore registers scoped, for a context
/// registered with scoped <c>AddDbContext</c>.
/// </remarks>
public interface ISaveCapability<in TContext>
    where TContext : DbContext
{
    /// <summary>
    /// The key that the model declares with
    /// <see cref="SaveCapabilityModelBuilderExtensions.HasSaveCapability(ModelBuilder, string, string)"/>.
    /// </summary>
    /// <remarks>Keys are ordinal. A save of a model that declares a capability fails when a
    /// registered capability of the context has a blank key or an undefined <see cref="Phase"/>, or
    /// when two have the same key.</remarks>
    string Key { get; }

    /// <summary>When the capability runs in a save.</summary>
    SaveCapabilityPhase Phase { get; }

    /// <summary>Runs the capability for a synchronous save.</summary>
    /// <param name="context">The saving context.</param>
    void Run(TContext context);

    /// <summary>Runs the capability for an asynchronous save.</summary>
    /// <param name="context">The saving context.</param>
    /// <param name="cancellationToken">The save's cancellation token.</param>
    /// <returns>A task that completes when the capability has run.</returns>
    /// <remarks>
    /// The default implementation calls <see cref="Run"/>. A capability that reads or writes the
    /// database implements it with asynchronous calls. After <paramref name="cancellationToken"/>
    /// is cancelled, a cancellation of another token, or a failure with a
    /// <see cref="System.Data.Common.DbException"/> in its chain, ends the save with an
    /// <see cref="OperationCanceledException"/> that has the save's token and that exception
    /// inside. Every other failure ends the save as it is. EF has written nothing by then, but what
    /// this and earlier capabilities did stays done.
    /// </remarks>
    Task RunAsync(TContext context, CancellationToken cancellationToken)
    {
        Run(context);
        return Task.CompletedTask;
    }
}
