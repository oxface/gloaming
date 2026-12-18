using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EntityFrameworkCore.Tests;

public sealed class CompositionTests
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommonInstallationIsIdempotentAndOnlyModelSelectedBindingsRun(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<ProbeContext>(
            "probe",
            CapabilityPhase.Validate,
            (provider, _) => provider.GetRequiredService<Counter>().Count++
        );
        services.TryAddGloamingCapability<ProbeContext>(
            "unselected",
            CapabilityPhase.Prepare,
            (_, _) => throw new InvalidOperationException("Unselected work must not run.")
        );
        services.TryAddGloamingCapability<ProbeContext>("probe", CapabilityPhase.Prepare, (_, _) =>
            throw new InvalidOperationException("The first binding must win.")
        );
        services.AddDbContext<ProbeContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .ConfigureGloamingCapabilities<ProbeContext>(provider)
                    .ConfigureGloamingCapabilities<ProbeContext>(provider)
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        await using var scope = provider.CreateAsyncScope();
        await SaveAsync(scope.ServiceProvider.GetRequiredService<ProbeContext>(), synchronous);
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingModelRequirementBindingFailsBeforeSelectedPreparation(bool synchronous)
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<MissingContext>(
            "probe",
            CapabilityPhase.Prepare,
            (provider, _) => provider.GetRequiredService<Counter>().Count++
        );
        services.AddDbContext<MissingContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .ConfigureGloamingCapabilities<MissingContext>(provider)
        );
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(scope.ServiceProvider.GetRequiredService<MissingContext>(), synchronous)
        );
        Assert.Equal(
            "Register the 'missing' capability for MissingContext with services.AddMissing.",
            failure.Message
        );
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Fact]
    public void ModelsReportTheCapabilitiesTheyDeclare()
    {
        using var probe = new ProbeContext(
            new DbContextOptionsBuilder<ProbeContext>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .Options
        );
        using var plain = new PlainContext(
            new DbContextOptionsBuilder<PlainContext>()
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .Options
        );

        Assert.True(probe.Model.RequiresGloamingCapability("probe"));
        Assert.False(probe.Model.RequiresGloamingCapability("missing"));
        Assert.False(plain.Model.RequiresGloamingCapability("probe"));
        Assert.Equal("AddProbe", probe.Model.FindAnnotation("Gloaming:Requires:probe")?.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CachedModelsSelectPerContextWhileExecutionUsesTheCurrentOperationScope(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<ProbeContext>(
            "probe",
            CapabilityPhase.Validate,
            (provider, _) => provider.GetRequiredService<Counter>().Count++
        );
        services.TryAddGloamingCapability<PlainContext>("probe", CapabilityPhase.Validate, (_, _) =>
            throw new InvalidOperationException("This model has no requirement.")
        );
        services.AddDbContext<ProbeContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .ConfigureGloamingCapabilities<ProbeContext>(provider)
        );
        services.AddDbContext<PlainContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .ConfigureGloamingCapabilities<PlainContext>(provider)
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        await using var first = provider.CreateAsyncScope();
        var firstDatabase = first.ServiceProvider.GetRequiredService<ProbeContext>();
        await SaveAsync(firstDatabase, synchronous);
        await SaveAsync(firstDatabase, synchronous);
        Assert.Equal(2, first.ServiceProvider.GetRequiredService<Counter>().Count);
        await SaveAsync(first.ServiceProvider.GetRequiredService<PlainContext>(), synchronous);
        await using var second = provider.CreateAsyncScope();
        var secondDatabase = second.ServiceProvider.GetRequiredService<ProbeContext>();
        Assert.Same(firstDatabase.Model, secondDatabase.Model);
        await SaveAsync(secondDatabase, synchronous);
        Assert.Equal(1, second.ServiceProvider.GetRequiredService<Counter>().Count);
        Assert.Equal(2, first.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PreparationOrderAndDetectedChangesAreVisibleToValidators(bool synchronous)
    {
        var services = new ServiceCollection();
        var trace = new List<string>();
        services.TryAddGloamingCapability<TrackedContext>(
            "validate-first",
            CapabilityPhase.Validate,
            (_, context) =>
            {
                Assert.Equal(EntityState.Modified, context.Entry(context.Item).State);
                Assert.Equal(2, context.Item.Value);
                trace.Add("validate-first");
            }
        );
        services.TryAddGloamingCapability<TrackedContext>(
            "prepare-first",
            CapabilityPhase.Prepare,
            (_, context) =>
            {
                context.Item.Value = 1;
                trace.Add("prepare-first");
            }
        );
        services.TryAddGloamingCapability<TrackedContext>(
            "validate-last",
            CapabilityPhase.Validate,
            (_, _) =>
            {
                trace.Add("validate-last");
                throw new ValidationStopped();
            }
        );
        services.TryAddGloamingCapability<TrackedContext>(
            "prepare-last",
            CapabilityPhase.Prepare,
            (_, context) =>
            {
                Assert.Equal(1, context.Item.Value);
                context.Item.Value = 2;
                trace.Add("prepare-last");
            }
        );
        AddContext<TrackedContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TrackedContext>();
        database.Attach(database.Item);

        // A rejected validation stops before SQL; native persistence is proved by adopters.
        await Assert.ThrowsAsync<ValidationStopped>(() => SaveAsync(database, synchronous));
        Assert.Equal(["prepare-first", "prepare-last", "validate-first", "validate-last"], trace);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task SwallowedNestedSaveStillFaultsTheOuterOperation(
        bool synchronous,
        bool nestedSynchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<ProbeContext>(
            "probe",
            CapabilityPhase.Prepare,
            (provider, context) =>
            {
                provider.GetRequiredService<Counter>().Count++;
                Assert.Throws<InvalidOperationException>(() => context.SaveChanges());
            },
            async (provider, context, _) =>
            {
                provider.GetRequiredService<Counter>().Count++;
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    SaveAsync(context, nestedSynchronous)
                );
            }
        );
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ProbeContext>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(database, synchronous));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(database, synchronous));
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CallbackFailureRequiresANewOperationScope(bool synchronous)
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<ProbeContext>(
            "probe",
            CapabilityPhase.Validate,
            (provider, _) =>
            {
                if (++provider.GetRequiredService<Counter>().Count == 1)
                    throw new ValidationStopped();
            }
        );
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var failed = provider.CreateAsyncScope();
        var database = failed.ServiceProvider.GetRequiredService<ProbeContext>();
        await Assert.ThrowsAsync<ValidationStopped>(() => SaveAsync(database, synchronous));
        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(database, synchronous));
        Assert.Equal(1, failed.ServiceProvider.GetRequiredService<Counter>().Count);

        await using var fresh = provider.CreateAsyncScope();
        // The new operation supplies a valid candidate instead of reusing failed state.
        fresh.ServiceProvider.GetRequiredService<Counter>().Count = 1;
        await SaveAsync(fresh.ServiceProvider.GetRequiredService<ProbeContext>(), synchronous);
        Assert.Equal(2, fresh.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EarlierSuppressionRejectsRequiredCapabilitiesButPreservesNativeEmptyModels(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<ProbeContext>(
            "probe",
            CapabilityPhase.Prepare,
            (provider, _) => provider.GetRequiredService<Counter>().Count++
        );
        AddContext<ProbeContext>(services, suppress: true);
        AddContext<PlainContext>(services, suppress: true);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(scope.ServiceProvider.GetRequiredService<ProbeContext>(), synchronous)
        );
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<Counter>().Count);
        var plain = scope.ServiceProvider.GetRequiredService<PlainContext>();
        int result = synchronous ? plain.SaveChanges() : await plain.SaveChangesAsync(Token);
        Assert.Equal(17, result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnotherContextsBindingCannotSatisfyARequiredCapability(bool synchronous)
    {
        var services = new ServiceCollection();
        services.TryAddGloamingCapability<PlainContext>("probe", CapabilityPhase.Validate, (_, _) =>
            throw new ValidationStopped()
        );
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(scope.ServiceProvider.GetRequiredService<ProbeContext>(), synchronous)
        );
        Assert.Contains("probe", failure.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AsyncCallbacksReceiveCancellationAndLaterCapabilitiesDoNotRun()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<MissingContext>(
            "probe",
            CapabilityPhase.Prepare,
            (_, _) => throw new ValidationStopped(),
            (_, _, token) =>
            {
                Assert.Equal(cancellation.Token, token);
                cancellation.Cancel();
                token.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            }
        );
        services.TryAddGloamingCapability<MissingContext>(
            "missing",
            CapabilityPhase.Validate,
            (provider, _) => provider.GetRequiredService<Counter>().Count++
        );
        AddContext<MissingContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<MissingContext>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            database.SaveChangesAsync(cancellation.Token)
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() => database.SaveChangesAsync(Token));
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveCoordinatorAddsOneScanForValidatorsReadingEntries(bool synchronous)
    {
        var services = new ServiceCollection();
        var scans = new List<string>();
        void Count(object? sender, DetectChangesEventArgs args) => scans.Add("scan");
        services.TryAddGloamingCapability<TrackedContext>(
            "prepare-first",
            CapabilityPhase.Prepare,
            (_, context) => context.ChangeTracker.DetectingAllChanges += Count
        );
        services.TryAddGloamingCapability<TrackedContext>(
            "prepare-last",
            CapabilityPhase.Prepare,
            (_, context) => context.Item.Value = 3
        );
        services.TryAddGloamingCapability<TrackedContext>(
            "validate-first",
            CapabilityPhase.Validate,
            (_, context) =>
            {
                Assert.Equal(
                    EntityState.Modified,
                    Assert.Single(context.ChangeTracker.Entries()).State
                );
                scans.Add("validate-first");
            }
        );
        services.TryAddGloamingCapability<TrackedContext>(
            "validate-last",
            CapabilityPhase.Validate,
            (_, context) =>
            {
                Assert.Equal(
                    3,
                    context.Entry(context.Item).Property(item => item.Value).CurrentValue
                );
                Assert.Single(context.ChangeTracker.Entries());
                scans.Add("validate-last");
                context.ChangeTracker.DetectingAllChanges -= Count;
                throw new ValidationStopped();
            }
        );
        AddContext<TrackedContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<TrackedContext>();
        database.Attach(database.Item);

        await Assert.ThrowsAsync<ValidationStopped>(() => SaveAsync(database, synchronous));
        Assert.Equal(["scan", "validate-first", "validate-last"], scans);
        Assert.True(database.ChangeTracker.AutoDetectChangesEnabled);
    }

    // With automatic detection off, native EF writes only the states the tracker already holds.
    // The save coordinator detects nothing either: validators see the same states, and an edit
    // nobody detected is neither validated nor saved until the consumer detects it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithAutomaticDetectionOffTheSaveCoordinatorDetectsNothing(bool synchronous)
    {
        var services = new ServiceCollection();
        var seen = new List<EntityState>();
        services.TryAddGloamingCapability<ValidatedContext>(
            "validate",
            CapabilityPhase.Validate,
            (_, context) =>
            {
                var state = context.Entry(context.Item).State;
                seen.Add(state);
                if (state != EntityState.Unchanged)
                    throw new ValidationStopped();
            }
        );
        AddContext<ValidatedContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ValidatedContext>();
        database.Attach(database.Item);
        database.ChangeTracker.AutoDetectChangesEnabled = false;
        database.Item.Value = 3;
        int scans = 0;
        database.ChangeTracker.DetectingAllChanges += (_, _) => scans++;

        // Nothing is detected, so EF finds nothing to write and opens no connection.
        int saved = synchronous ? database.SaveChanges() : await database.SaveChangesAsync(Token);
        Assert.Equal(0, saved);
        Assert.Equal([EntityState.Unchanged], seen);
        Assert.Equal(0, scans);
        Assert.Equal(EntityState.Unchanged, database.Entry(database.Item).State);
        Assert.False(database.ChangeTracker.AutoDetectChangesEnabled);

        // Once the consumer detects the edit, the validator sees it.
        database.ChangeTracker.DetectChanges();
        await Assert.ThrowsAsync<ValidationStopped>(() => SaveAsync(database, synchronous));
        Assert.Equal([EntityState.Unchanged, EntityState.Modified], seen);
    }

    // A plan without Validate bindings needs no detected proposal: EF's own pass, when automatic
    // detection is on, is the save's only scan.
    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(true, false)]
    public async Task PreparationOnlyPlansAddNoScan(bool synchronous, bool autoDetect)
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.TryAddGloamingCapability<PreparedContext>(
            "prepare",
            CapabilityPhase.Prepare,
            (provider, _) => provider.GetRequiredService<Counter>().Count++
        );
        AddContext<PreparedContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<PreparedContext>();
        database.Attach(database.Item);
        database.ChangeTracker.AutoDetectChangesEnabled = autoDetect;
        int scans = 0;
        database.ChangeTracker.DetectingAllChanges += (_, _) => scans++;

        int saved = synchronous ? database.SaveChanges() : await database.SaveChangesAsync(Token);
        Assert.Equal(0, saved);
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
        Assert.Equal(autoDetect ? 1 : 0, scans);
    }

    // A factory, pooled or not, builds every context from one options instance and so shares one
    // save coordinator; each context lease still keeps its own operation.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContextsSharingOptionsKeepTheirOwnOperation(bool pooled)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int validations = 0;
        var services = new ServiceCollection();
        services.TryAddGloamingCapability<ProbeContext>(
            "probe",
            CapabilityPhase.Validate,
            (_, _) =>
            {
                if (Interlocked.Increment(ref validations) == 1)
                    throw new ValidationStopped();
            },
            async (_, _, token) =>
            {
                if (Interlocked.Increment(ref validations) == 2)
                {
                    entered.SetResult();
                    await release.Task.WaitAsync(token);
                }
            }
        );
        void Configure(IServiceProvider provider, DbContextOptionsBuilder options) =>
            options
                .UseNpgsql("Host=unused;Database=unused;Username=unused")
                .ConfigureGloamingCapabilities<ProbeContext>(provider)
                .AddInterceptors(new SuppressSave());
        if (pooled)
            services.AddPooledDbContextFactory<ProbeContext>(Configure);
        else
            services.AddDbContextFactory<ProbeContext>(Configure);
        await using var provider = services.BuildServiceProvider();
        var contexts = provider.GetRequiredService<IDbContextFactory<ProbeContext>>();

        await using (var failed = contexts.CreateDbContext())
        {
            Assert.Throws<ValidationStopped>(() => failed.SaveChanges());
            Assert.Equal(
                "Discard a failed capability operation; nested saving is unsupported.",
                Assert.Throws<InvalidOperationException>(() => failed.SaveChanges()).Message
            );
        }

        // A pooled factory rents the failed instance again, under a new lease.
        await using var held = contexts.CreateDbContext();
        var holding = held.SaveChangesAsync(Token);
        // A save that fails instead of reaching the held validator reports its failure here.
        if (await Task.WhenAny(entered.Task, holding) == holding)
            await holding;
        try
        {
            await using var other = contexts.CreateDbContext();
            Assert.Equal(17, await other.SaveChangesAsync(Token));
        }
        finally
        {
            release.TrySetResult();
        }

        Assert.Equal(17, await holding);
        Assert.Equal(3, validations);
    }

    private static void AddContext<TContext>(IServiceCollection services, bool suppress = false)
        where TContext : DbContext =>
        services.AddDbContext<TContext>(
            (provider, options) =>
            {
                options.UseNpgsql("Host=unused;Database=unused;Username=unused");
                if (suppress)
                    options.AddInterceptors(new SuppressSave());

                options.ConfigureGloamingCapabilities<TContext>(provider);
            }
        );

    private sealed class SuppressSave : SaveChangesInterceptor
    {
        public override InterceptionResult<int> SavingChanges(
            DbContextEventData eventData,
            InterceptionResult<int> result
        ) => InterceptionResult<int>.SuppressWithResult(17);

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        ) => ValueTask.FromResult(InterceptionResult<int>.SuppressWithResult(17));
    }

    private sealed class ValidationStopped : Exception;

    private sealed class Item
    {
        public int Id { get; set; } = 1;
        public int Value { get; set; }
    }

    private sealed class TrackedContext(DbContextOptions<TrackedContext> options)
        : DbContext(options)
    {
        internal Item Item { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(item => item.Id);
            modelBuilder
                .RequireGloamingCapability("validate-first", "AddValidateFirst")
                .RequireGloamingCapability("validate-last", "AddValidateLast")
                .RequireGloamingCapability("prepare-first", "AddPrepareFirst")
                .RequireGloamingCapability("prepare-last", "AddPrepareLast");
        }
    }

    private sealed class ValidatedContext(DbContextOptions<ValidatedContext> options)
        : DbContext(options)
    {
        internal Item Item { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(item => item.Id);
            modelBuilder.RequireGloamingCapability("validate", "AddValidate");
        }
    }

    private sealed class PreparedContext(DbContextOptions<PreparedContext> options)
        : DbContext(options)
    {
        internal Item Item { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(item => item.Id);
            modelBuilder.RequireGloamingCapability("prepare", "AddPrepare");
        }
    }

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

    private sealed class ProbeContext(DbContextOptions<ProbeContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.RequireGloamingCapability("probe", "AddProbe");
    }

    private sealed class MissingContext(DbContextOptions<MissingContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder
                .RequireGloamingCapability("probe", "AddProbe")
                .RequireGloamingCapability("missing", "AddMissing");
    }

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options);
}
