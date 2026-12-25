using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlServer.IntegrationTests;

// A consumer's context whose model holds only what the test configures, under the conventions, if
// any, that the consumer gives every property of a type. It never opens a connection. With the
// shared service provider EF would keep the model of the first context.
internal sealed class MappingContext(
    DbContextOptions<MappingContext> options,
    Action<ModelBuilder> configure,
    Action<ModelConfigurationBuilder>? conventions
) : DbContext(options)
{
    internal static MappingContext Create(
        Action<ModelBuilder> configure,
        Action<ModelConfigurationBuilder>? conventions = null
    ) =>
        new(
            new DbContextOptionsBuilder<MappingContext>()
                .UseSqlServer("Server=not-opened")
                .EnableServiceProviderCaching(false)
                .Options,
            configure,
            conventions
        );

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        conventions?.Invoke(configurationBuilder);

    protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
}
