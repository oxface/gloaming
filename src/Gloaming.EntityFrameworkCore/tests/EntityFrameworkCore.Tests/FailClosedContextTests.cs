using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.Tests;

// The README's pattern: a context whose OnConfiguring installs the save coordinator with a provider
// that holds no registration, so that a save without its capabilities fails instead of succeeding
// unchecked.
public sealed class FailClosedContextTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(ContextForm.Context, false)]
    [InlineData(ContextForm.Context, true)]
    [InlineData(ContextForm.Factory, false)]
    [InlineData(ContextForm.Factory, true)]
    public async Task Save_WithNoCapabilityRegistered_IsRejectedNamingTheRegistration(
        ContextForm form,
        bool synchronous
    )
    {
        await using var provider = new ServiceCollection()
            .AddContext<FailClosedContext>(form)
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<FailClosedContext>(form);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, synchronous)
        );

        Assert.Contains("AddProbe", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FailClosedContext), failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_OnOptionsBuiltByHand_IsRejectedNamingTheRegistration(bool synchronous)
    {
        await using var database = new FailClosedContext(HandBuilt<FailClosedContext>().Options);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, synchronous)
        );

        Assert.Contains("AddProbe", failure.Message, StringComparison.Ordinal);
        Assert.Contains(nameof(FailClosedContext), failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ContextForm.Context, false)]
    [InlineData(ContextForm.Context, true)]
    [InlineData(ContextForm.Factory, false)]
    [InlineData(ContextForm.Factory, true)]
    [InlineData(ContextForm.PooledContext, false)]
    [InlineData(ContextForm.PooledContext, true)]
    [InlineData(ContextForm.PooledFactory, false)]
    [InlineData(ContextForm.PooledFactory, true)]
    public async Task Save_WithTheCapabilityRegistered_RunsItOnce(
        ContextForm form,
        bool synchronous
    )
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<Counter>()
            .AddContext<FailClosedContext>(form)
            .AddSaveCapability<FailClosedContext, CountingProbe<FailClosedContext>>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<FailClosedContext>(form);

        await SaveAsync(database, synchronous);

        Assert.Equal(1, provider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_OnOptionsBuiltByHandWithTheRegistrations_RunsTheCapabilityOnce(
        bool synchronous
    )
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<Counter>()
            .AddSaveCapability<FailClosedContext, CountingProbe<FailClosedContext>>()
            .BuildServiceProvider();
        await using var database = new FailClosedContext(
            HandBuilt<FailClosedContext>()
                .UseGloamingSaveCoordinator<FailClosedContext>(provider)
                .Options
        );

        await SaveAsync(database, synchronous);

        Assert.Equal(1, provider.GetRequiredService<Counter>().Count);
    }

    // EF refuses to let OnConfiguring change a pool's options, on the first use of the context and not
    // when the pool hands it out. With a registration, OnConfiguring changes nothing.
    [Theory]
    [InlineData(ContextForm.PooledContext, false)]
    [InlineData(ContextForm.PooledContext, true)]
    [InlineData(ContextForm.PooledFactory, false)]
    [InlineData(ContextForm.PooledFactory, true)]
    public async Task PooledContext_WithNoCapabilityRegistered_IsCreatedAndRejectsItsSave(
        ContextForm form,
        bool synchronous
    )
    {
        await using var provider = new ServiceCollection()
            .AddContext<FailClosedContext>(form)
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await using var database = scope.ServiceProvider.CreateContext<FailClosedContext>(form);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(database, synchronous)
        );

        Assert.Contains("OnConfiguring", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Interceptor_AddedBeforeTheCapabilitysRegistration_RunsBeforeTheCapability(
        bool synchronous
    )
    {
        int seen = -1;
        await using var provider = new ServiceCollection()
            .AddSingleton<Counter>()
            .AddDbContext<FailClosedContext>(
                (provider, options) =>
                    options
                        .UseNpgsql("Host=unused;Database=unused;Username=unused")
                        .AddInterceptors(
                            new OnSaving(() => seen = provider.GetRequiredService<Counter>().Count)
                        )
            )
            .AddSaveCapability<FailClosedContext, CountingProbe<FailClosedContext>>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        await SaveAsync(scope.ServiceProvider.GetRequiredService<FailClosedContext>(), synchronous);

        Assert.Equal(0, seen);
        Assert.Equal(1, provider.GetRequiredService<Counter>().Count);
    }

    // OnConfiguring in a base class names the base, and the registration the derived type: the
    // context has two save coordinators, and the one of the base finds no registration.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_WithThePatternNamingABaseOfTheRegisteredType_IsRejected(bool synchronous)
    {
        await using var provider = new ServiceCollection()
            .AddSingleton<Counter>()
            .AddContext<DerivedContext>(ContextForm.Context)
            .AddSaveCapability<DerivedContext, CountingProbe<DerivedContext>>()
            .BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(scope.ServiceProvider.GetRequiredService<DerivedContext>(), synchronous)
        );

        Assert.Contains(nameof(FailClosedBase), failure.Message, StringComparison.Ordinal);
    }

    private static DbContextOptionsBuilder<TContext> HandBuilt<TContext>()
        where TContext : DbContext =>
        new DbContextOptionsBuilder<TContext>().UseNpgsql(
            "Host=unused;Database=unused;Username=unused"
        );

    private static Task SaveAsync(DbContext context, bool synchronous)
    {
        if (!synchronous)
            return context.SaveChangesAsync(Token);

        context.SaveChanges();
        return Task.CompletedTask;
    }

    private sealed class Counter
    {
        internal int Count { get; set; }
    }

    private sealed class CountingProbe<TContext>(Counter counter) : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => "probe";

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(TContext context) => counter.Count++;
    }

    private sealed class OnSaving(Action saving) : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        )
        {
            saving();
            return result;
        }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            saving();
            return ValueTask.FromResult(result);
        }
    }

    private sealed class FailClosedContext(DbContextOptions<FailClosedContext> options)
        : DbContext(options)
    {
        private static readonly ServiceProvider NoCapabilities =
            new ServiceCollection().BuildServiceProvider();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseGloamingSaveCoordinator<FailClosedContext>(NoCapabilities);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.HasSaveCapability("probe", "AddProbe");
    }

    private abstract class FailClosedBase(DbContextOptions options) : DbContext(options)
    {
        private static readonly ServiceProvider NoCapabilities =
            new ServiceCollection().BuildServiceProvider();

        protected override void OnConfiguring(DbContextOptionsBuilder options) =>
            options.UseGloamingSaveCoordinator<FailClosedBase>(NoCapabilities);

        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.HasSaveCapability("probe", "AddProbe");
    }

    private sealed class DerivedContext(DbContextOptions<DerivedContext> options)
        : FailClosedBase(options);
}
