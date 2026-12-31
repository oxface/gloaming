using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.Tests;

public sealed class VerifySaveCapabilitiesTests
{
    // The keys that DeclaringContext declares, in ordinal order.
    private static readonly string[] Keys = ["Zeta", "alpha", "beta"];

    [Theory]
    [InlineData(ContextForm.Context)]
    [InlineData(ContextForm.Factory)]
    [InlineData(ContextForm.PooledContext)]
    [InlineData(ContextForm.PooledFactory)]
    public async Task RegisteredContext_WithEveryCapability_ReturnsTheKeysInOrderAndRunsNone(
        ContextForm form
    )
    {
        var services = new ServiceCollection().AddContext<DeclaringContext>(form);
        AddAll<DeclaringContext>(services);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<DeclaringContext>(form);

        Assert.Equal(Keys, database.VerifySaveCapabilities());

        // The same capabilities do run in a save.
        Assert.Throws<CapabilityRan>(() => database.SaveChanges());
    }

    [Theory]
    [InlineData(ContextForm.Context)]
    [InlineData(ContextForm.Factory)]
    [InlineData(ContextForm.PooledContext)]
    [InlineData(ContextForm.PooledFactory)]
    public async Task RegisteredContext_WithOneCapability_IsRefusedNamingTheOthers(ContextForm form)
    {
        await using var provider = new ServiceCollection()
            .AddContext<DeclaringContext>(form)
            .AddSaveCapability<DeclaringContext, Alpha<DeclaringContext>>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<DeclaringContext>(form);

        string message = Refused(database);

        Assert.DoesNotContain("AddAlpha", message, StringComparison.Ordinal);
        Assert.Contains("AddBeta", message, StringComparison.Ordinal);
        Assert.Contains("AddZeta", message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ContextForm.Context)]
    [InlineData(ContextForm.Factory)]
    [InlineData(ContextForm.PooledContext)]
    [InlineData(ContextForm.PooledFactory)]
    public async Task RegisteredContext_WithNoCapability_IsRefusedNamingAllAndTheInstallation(
        ContextForm form
    )
    {
        await using var provider = new ServiceCollection()
            .AddContext<DeclaringContext>(form)
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<DeclaringContext>(form);

        string message = Refused(database);

        AssertNamesAll(message);
        AssertSaysThatNoneIsInstalled(message);
    }

    [Fact]
    public async Task OptionsBuiltByHand_WithEveryCapability_ReturnTheKeysAndRunNone()
    {
        var services = new ServiceCollection();
        AddAll<DeclaringContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var database = new DeclaringContext(
            HandBuilt<DeclaringContext, DeclaringContext>(provider)
        );

        Assert.Equal(Keys, database.VerifySaveCapabilities());
    }

    [Fact]
    public async Task OptionsBuiltByHand_WithOneCapability_AreRefusedNamingTheOthers()
    {
        await using var provider = new ServiceCollection()
            .AddSaveCapability<DeclaringContext, Alpha<DeclaringContext>>()
            .BuildServiceProvider();
        await using var database = new DeclaringContext(
            HandBuilt<DeclaringContext, DeclaringContext>(provider)
        );

        string message = Refused(database);

        Assert.DoesNotContain("AddAlpha", message, StringComparison.Ordinal);
        Assert.Contains("AddBeta", message, StringComparison.Ordinal);
        Assert.Contains("AddZeta", message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OptionsBuiltByHand_WithoutTheSaveCoordinator_AreRefusedNamingItsInstallation()
    {
        await using var database = new DeclaringContext(HandBuilt<DeclaringContext>().Options);

        string message = Refused(database);

        AssertNamesAll(message);
        AssertSaysThatNoneIsInstalled(message);
    }

    // Contexts share the model, and a save without the save coordinator leaves nothing on it.
    [Fact]
    public async Task SharedModel_AfterARefusalWithoutTheSaveCoordinator_HoldsNothingNew()
    {
        // An EF service provider of its own builds the model anew.
        await using var database = new DeclaringContext(
            HandBuilt<DeclaringContext>().EnableServiceProviderCaching(false).Options
        );
        string[] before = GloamingRuntimeAnnotations(database);

        Refused(database);

        Assert.Equal(before, GloamingRuntimeAnnotations(database));
    }

    // The two share one selection: a save names the first missing registration alone, with one line of
    // what the call lists.
    [Fact]
    public async Task ContextWithThePattern_WithNoCapability_IsRefusedNamingAllAndTheSavesOwnLine()
    {
        await using var database = new FailClosedContext(HandBuilt<FailClosedContext>().Options);

        string message = Refused(database);

        AssertNamesAll(message);
        var save = Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        Assert.Contains(save.Message, message, StringComparison.Ordinal);
        Assert.Contains("AddZeta", save.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AddAlpha", save.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("AddBeta", save.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ContextWithThePattern_WithEveryCapability_ReturnsTheKeys()
    {
        var services = new ServiceCollection().AddContext<FailClosedContext>(ContextForm.Context);
        AddAll<FailClosedContext>(services);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        Assert.Equal(
            Keys,
            scope.ServiceProvider.GetRequiredService<FailClosedContext>().VerifySaveCapabilities()
        );
    }

    // EF can't configure such a context, so its own refusal gets out as it is.
    [Theory]
    [InlineData(ContextForm.PooledContext)]
    [InlineData(ContextForm.PooledFactory)]
    public async Task PooledContextWithThePattern_WithNoCapability_IsRefusedByEntityFramework(
        ContextForm form
    )
    {
        await using var provider = new ServiceCollection()
            .AddContext<FailClosedContext>(form)
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<FailClosedContext>(form);

        string message = Refused(database);

        var save = Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        Assert.Equal(save.Message, message);
    }

    [Fact]
    public async Task SaveCoordinatorOfABaseType_WithItsCapabilities_ReturnsTheKeys()
    {
        var services = new ServiceCollection();
        AddAll<BaseContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var database = new DerivedContext(
            HandBuilt<DerivedContext, BaseContext>(provider)
        );

        Assert.Equal(Keys, database.VerifySaveCapabilities());
    }

    [Fact]
    public async Task SaveCoordinatorsOfABaseAndTheContextType_EachMissingAnother_AreBothReported()
    {
        await using var provider = new ServiceCollection()
            .AddSaveCapability<BaseContext, Alpha<BaseContext>>()
            .AddSaveCapability<BaseContext, Beta<BaseContext>>()
            .AddSaveCapability<DerivedContext, Beta<DerivedContext>>()
            .AddSaveCapability<DerivedContext, Zeta<DerivedContext>>()
            .BuildServiceProvider();
        var options = HandBuilt<DerivedContext>();
        options
            .UseGloamingSaveCoordinator<BaseContext>(provider)
            .UseGloamingSaveCoordinator<DerivedContext>(provider);
        await using var database = new DerivedContext(options.Options);

        string[] lines = Refused(database).Split('\n');

        Assert.Contains(
            nameof(BaseContext),
            Assert.Single(lines, line => line.Contains("AddZeta", StringComparison.Ordinal)),
            StringComparison.Ordinal
        );
        Assert.Contains(
            nameof(DerivedContext),
            Assert.Single(lines, line => line.Contains("AddAlpha", StringComparison.Ordinal)),
            StringComparison.Ordinal
        );
        Assert.DoesNotContain(lines, line => line.Contains("AddBeta", StringComparison.Ordinal));
    }

    // As in a save, also when the model declares nothing.
    [Fact]
    public async Task SaveCoordinatorOfAnUnrelatedType_OnAnyModel_IsRefusedAsInASave()
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        await using var declaring = new DeclaringContext(
            HandBuilt<DeclaringContext, PlainContext>(provider)
        );
        await using var plain = new PlainContext(
            HandBuilt<PlainContext, DeclaringContext>(provider)
        );

        foreach (DbContext database in new DbContext[] { declaring, plain })
        {
            string message = Refused(database);

            var save = Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
            Assert.Equal(save.Message, message);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Model_WithoutDeclarations_ReturnsNoKey(bool installed)
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var options = HandBuilt<PlainContext>();
        if (installed)
            options.UseGloamingSaveCoordinator<PlainContext>(provider);

        await using var database = new PlainContext(options.Options);

        Assert.Empty(database.VerifySaveCapabilities());
    }

    [Theory]
    [InlineData("alpha", SaveCapabilityPhase.Validate)]
    [InlineData(" ", SaveCapabilityPhase.Validate)]
    [InlineData("other", (SaveCapabilityPhase)0)]
    public async Task InvalidCapability_BesideEveryDeclaredOne_IsRefusedAsInASave(
        string key,
        SaveCapabilityPhase phase
    )
    {
        var services = new ServiceCollection();
        AddAll<DeclaringContext>(services);
        services.AddSingleton<ISaveCapability<DeclaringContext>>(
            new Probe<DeclaringContext>(key, phase)
        );
        await using var provider = services.BuildServiceProvider();
        await using var database = new DeclaringContext(
            HandBuilt<DeclaringContext, DeclaringContext>(provider)
        );

        string message = Refused(database);

        var save = Assert.Throws<InvalidOperationException>(() => database.SaveChanges());
        Assert.Equal(save.Message, message);
    }

    private static string Refused(DbContext database) =>
        Assert.Throws<InvalidOperationException>(() => database.VerifySaveCapabilities()).Message;

    private static string[] GloamingRuntimeAnnotations(DbContext database) =>
        [
            .. database
                .Model.GetRuntimeAnnotations()
                .Select(annotation => annotation.Name)
                .Where(name => name.StartsWith("Gloaming:", StringComparison.Ordinal)),
        ];

    private static void AssertNamesAll(string message)
    {
        Assert.Contains("AddAlpha", message, StringComparison.Ordinal);
        Assert.Contains("AddBeta", message, StringComparison.Ordinal);
        Assert.Contains("AddZeta", message, StringComparison.Ordinal);
    }

    private static void AssertSaysThatNoneIsInstalled(string message)
    {
        Assert.Contains("no save coordinator", message, StringComparison.Ordinal);
        Assert.Contains(
            "UseGloamingSaveCoordinator<DeclaringContext>",
            message,
            StringComparison.Ordinal
        );
    }

    private static DbContextOptionsBuilder<TContext> HandBuilt<TContext>()
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>().UseNpgsql(
            "Host=unused;Database=unused;Username=unused"
        );

    // The save coordinator that the options get can be one for another type than their context.
    private static DbContextOptions<TContext> HandBuilt<TContext, TCoordinated>(
        IServiceProvider provider
    )
        where TContext : DbContext
        where TCoordinated : DbContext
    {
        var options = HandBuilt<TContext>();
        options.UseGloamingSaveCoordinator<TCoordinated>(provider);
        return options.Options;
    }

    private static void AddAll<TContext>(IServiceCollection services)
        where TContext : DbContext =>
        services
            .AddSaveCapability<TContext, Alpha<TContext>>()
            .AddSaveCapability<TContext, Beta<TContext>>()
            .AddSaveCapability<TContext, Zeta<TContext>>();

    private static void Declare(ModelBuilder model) =>
        model
            .HasSaveCapability("beta", "AddBeta")
            .HasSaveCapability("Zeta", "AddZeta")
            .HasSaveCapability("alpha", "AddAlpha");

    private sealed class CapabilityRan : Exception;

    private class Probe<TContext>(string key, SaveCapabilityPhase phase) : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => key;

        public SaveCapabilityPhase Phase => phase;

        public void Run(TContext context) => throw new CapabilityRan();
    }

    private sealed class Alpha<TContext>() : Probe<TContext>("alpha", SaveCapabilityPhase.Validate)
        where TContext : DbContext;

    private sealed class Beta<TContext>() : Probe<TContext>("beta", SaveCapabilityPhase.Prepare)
        where TContext : DbContext;

    private sealed class Zeta<TContext>() : Probe<TContext>("Zeta", SaveCapabilityPhase.Validate)
        where TContext : DbContext;

    private sealed class DeclaringContext(DbContextOptions<DeclaringContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => Declare(modelBuilder);
    }

    private sealed class FailClosedContext(DbContextOptions<FailClosedContext> options)
        : DbContext(options)
    {
        private static readonly ServiceProvider NoCapabilities =
            new ServiceCollection().BuildServiceProvider();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseGloamingSaveCoordinator<FailClosedContext>(NoCapabilities);

        protected override void OnModelCreating(ModelBuilder modelBuilder) => Declare(modelBuilder);
    }

    private abstract class BaseContext(DbContextOptions options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) => Declare(modelBuilder);
    }

    private sealed class DerivedContext(DbContextOptions<DerivedContext> options)
        : BaseContext(options);

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options);
}
