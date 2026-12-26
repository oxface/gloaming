using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.MappingBehaviour;

// A consumer's context whose model holds only what the test configures, under the conventions, if
// any, that the consumer gives every property of a type. With the shared service provider EF would
// keep the model of the first context.
public sealed class MappingContext(
    DbContextOptions<MappingContext> options,
    Action<ModelBuilder> configure,
    Action<ModelConfigurationBuilder>? conventions
) : DbContext(options)
{
    // The options select the provider, and what the mapping package's README asks for beside it.
    public static MappingContext Create(
        Action<DbContextOptionsBuilder> configureOptions,
        Action<ModelBuilder> configure,
        Action<ModelConfigurationBuilder>? conventions = null
    )
    {
        var options = new DbContextOptionsBuilder<MappingContext>().EnableServiceProviderCaching(
            false
        );
        configureOptions(options);
        return new(options.Options, configure, conventions);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        conventions?.Invoke(configurationBuilder);

    protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
}
