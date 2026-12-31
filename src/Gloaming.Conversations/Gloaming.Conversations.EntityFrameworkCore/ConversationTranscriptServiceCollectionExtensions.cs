using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Gloaming.Conversations.EntityFrameworkCore;

/// <summary>Registers the service that opens conversation transcripts.</summary>
public static class ConversationTranscriptServiceCollectionExtensions
{
    /// <summary>Registers <see cref="ConversationTranscripts{TContext}"/> for one context as a scoped service.</summary>
    /// <remarks>
    /// A second call for the same context changes nothing. It registers neither the context factory,
    /// which the application adds with <c>AddDbContextFactory</c> and the scoped lifetime, nor the
    /// save guard, which it adds once per context with <c>AddPartitionedRecordsSaveGuard</c> of
    /// <c>Gloaming.EntityFrameworkCore</c>. Without a factory, resolving the service fails.
    /// </remarks>
    /// <typeparam name="TContext">The context whose model maps the transcript.</typeparam>
    /// <param name="services">The application's service collection.</param>
    /// <returns><paramref name="services"/>, for chaining.</returns>
    public static IServiceCollection AddConversationTranscript<TContext>(
        this IServiceCollection services
    )
        where TContext : DbContext
    {
        ArgumentNullException.ThrowIfNull(services);

        services.TryAddScoped<ConversationTranscripts<TContext>>();
        return services;
    }
}
