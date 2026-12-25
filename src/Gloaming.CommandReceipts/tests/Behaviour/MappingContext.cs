using Microsoft.EntityFrameworkCore;

namespace Gloaming.CommandReceipts.Behaviour;

// A consumer's context whose model holds only what the test configures, under the conventions, if
// any, that the consumer gives every property of a type. With the shared service provider EF would
// keep the model of the first context.
internal sealed class MappingContext(
    DbContextOptions<MappingContext> options,
    Action<ModelBuilder> configure,
    Action<ModelConfigurationBuilder>? conventions
) : DbContext(options)
{
    internal static MappingContext Create(
        MappedTableHarness harness,
        Action<ModelBuilder> configure,
        Action<ModelConfigurationBuilder>? conventions = null
    )
    {
        var options = new DbContextOptionsBuilder<MappingContext>().EnableServiceProviderCaching(
            false
        );
        harness.Database.Use(options, harness.Database.UnreachableConnection);
        harness.Configure(options);
        return new(options.Options, configure, conventions);
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        conventions?.Invoke(configurationBuilder);

    protected override void OnModelCreating(ModelBuilder modelBuilder) => configure(modelBuilder);
}
