using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore;

/// <summary>Registers the save guard for partitioned records with the save coordinator.</summary>
/// <remarks>Agent history, agent checkpoints and conversation transcripts are such
/// records.</remarks>
public static class PartitionedRecordsServiceCollectionExtensions
{
    /// <summary>
    /// Registers the save guard of every tracked <see cref="IPartitionedRecord"/> for one context
    /// and installs the save coordinator that runs it.
    /// </summary>
    /// <remarks>
    /// Every partitioned record the context inserts must belong to the one partition that
    /// <paramref name="partitionKey"/> returns, and no tracked one may be modified or deleted. A
    /// save that breaks a rule throws <see cref="InvalidOperationException"/>, and one whose
    /// selector returns a key that <see cref="PartitionedRecords.RequireKey"/> refuses throws
    /// <see cref="ArgumentException"/>.
    /// </remarks>
    /// <typeparam name="TContext">The saving context.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <param name="partitionKey">
    /// Returns the key of the partition that the saving context may write to. It is called once per
    /// save, and only when the save inserts a partitioned record.
    /// </param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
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
                !item.IsKeyedService
                && item.ImplementationInstance is PartitionedRecordsGuard<TContext>
            )
        )
            throw new InvalidOperationException(
                $"{typeof(ISaveCapability<TContext>)} is already registered for partitioned records; register it once."
            );

        services.AddSingleton<ISaveCapability<TContext>>(
            new PartitionedRecordsGuard<TContext>(partitionKey)
        );
        return services.InstallSaveCoordinator<TContext>();
    }
}
