using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore;

/// <summary>
/// Registers the save guard for partitioned records, such as agent history, agent checkpoints and
/// conversation transcripts, with the save coordinator.
/// </summary>
public static class PartitionedRecordsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the save guard of every tracked <see cref="IPartitionedRecord"/> for one context
    /// and installs the save coordinator that runs it.
    /// </summary>
    /// <remarks>
    /// Every partitioned record the context inserts must belong to the one partition
    /// <paramref name="partitionKey"/> returns, and no tracked one may be modified or deleted.
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">
    /// Returns the context's admitted partition key. It is called once per save, and only when the
    /// save inserts a partitioned record; its result must pass
    /// <see cref="PartitionedRecords.RequireKey"/>.
    /// </param>
    /// <returns><paramref name="services"/>.</returns>
    /// <exception cref="InvalidOperationException">The save guard is already registered for
    /// <typeparamref name="TContext"/>.</exception>
    public static IServiceCollection AddPartitionedRecordsSaveGuard<TContext>(
        this IServiceCollection services,
        Func<TContext, string> partitionKey
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(partitionKey);
        // A dropped second call would hide another selector.
        if (
            services.Any(item =>
                !item.IsKeyedService && item.ImplementationInstance is Guard<TContext>
            )
        )
            throw new InvalidOperationException(
                $"{typeof(ISaveCapability<TContext>)} is already registered for partitioned records; register it once."
            );

        services.AddSingleton<ISaveCapability<TContext>>(new Guard<TContext>(partitionKey));
        return services.InstallSaveCoordinator<TContext>();
    }

    private sealed class Guard<TContext>(Func<TContext, string> partitionKey)
        : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => PartitionedRecords.CapabilityKey;

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(TContext context) =>
            PartitionedRecords.ValidateTracked(context, () => partitionKey(context));
    }
}
