using System.Data.Common;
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
    public async Task RepeatedInstallationAndRegistration_OnSave_RunOnlyTheDeclaredCapabilityOnce(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);
        AddCallback<ProbeContext>(services, "unselected", SaveCapabilityPhase.Prepare, (_, _) =>
            throw new InvalidOperationException("Unselected work must not run.")
        );
        // The same capability type with the same lifetime again is ignored.
        services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);
        services.AddDbContext<ProbeContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .UseGloamingSaveCoordinator<ProbeContext>(provider)
                    .UseGloamingSaveCoordinator<ProbeContext>(provider)
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true }
        );
        await using var scope = provider.CreateAsyncScope();
        await SaveAsync(scope.ServiceProvider.GetRequiredService<ProbeContext>(), synchronous);
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
        Assert.Single(services, service => service.ImplementationType == typeof(CountingProbe));
    }

    // EF applies the context's configurations in registration order, so where the registration
    // stands decides whether a capability runs before or after the consumer's own interceptor.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Capability_RegisteredBeforeOrAfterAddDbContext_RunsInThatOrderWithInterceptors(
        bool after,
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        if (!after)
            services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);

        int seen = -1;
        services.AddDbContext<ProbeContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .AddInterceptors(
                        new OnSaving(() => seen = provider.GetRequiredService<Counter>().Count)
                    )
        );
        if (after)
            services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);

        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();
        await SaveAsync(scope.ServiceProvider.GetRequiredService<ProbeContext>(), synchronous);
        Assert.Equal(after ? 0 : 1, seen);
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Fact]
    public void Capability_RegisteredAgainWithAnotherLifetime_IsRefusedNamingTheContext()
    {
        var services = new ServiceCollection();
        services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);
        var registered = services.ToArray();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            services.AddSaveCapability<ProbeContext, CountingProbe>()
        );

        Assert.Contains(typeof(ProbeContext).FullName!, refusal.Message);
        Assert.Equal(registered, services);
    }

    // An asynchronous save of a capability that implements only Run runs Run.
    [Fact]
    public async Task CapabilityWithOnlyRun_OnAsynchronousSave_IsRun()
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<ProbeContext>().SaveChangesAsync(Token);
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    // Two capability types with one key, a blank key or an undefined phase fail every save of a
    // model that declares a capability, before any capability runs.
    [Theory]
    [InlineData("probe", SaveCapabilityPhase.Validate)]
    [InlineData(" ", SaveCapabilityPhase.Validate)]
    [InlineData("other", (SaveCapabilityPhase)0)]
    public async Task InvalidCapabilityRegistration_OnEverySave_IsRejectedBeforeAnyCapabilityRuns(
        string key,
        SaveCapabilityPhase phase
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        services.AddSaveCapability<ProbeContext, CountingProbe>(ServiceLifetime.Scoped);
        AddCallback<ProbeContext>(services, key, phase, (_, _) => { });
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ProbeContext>();
        foreach (bool synchronous in new[] { true, false, true })
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                SaveAsync(database, synchronous)
            );

        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Fact]
    public void CapabilityLifetime_WhenUndefined_IsRejected() =>
        Assert.Equal(
            "lifetime",
            Assert
                .Throws<ArgumentOutOfRangeException>(() =>
                    new ServiceCollection().AddSaveCapability<ProbeContext, CountingProbe>(
                        (ServiceLifetime)7
                    )
                )
                .ParamName
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_WithoutADeclaredCapabilitysRegistration_IsRejectedBeforeAnyPreparation(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<MissingContext>(services, "probe", SaveCapabilityPhase.Prepare, (provider, _) =>
            provider.GetRequiredService<Counter>().Count++
        );
        services.AddDbContext<MissingContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .UseGloamingSaveCoordinator<MissingContext>(provider)
        );
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SaveAsync(scope.ServiceProvider.GetRequiredService<MissingContext>(), synchronous)
        );
        Assert.Contains("missing", failure.Message);
        Assert.Contains("AddMissing", failure.Message);
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    // An options builder accepts the save coordinator of any context type; the save refuses it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SaveCoordinator_InstalledForAnotherContextType_RejectsTheSave(
        bool synchronous
    )
    {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var options = new DbContextOptionsBuilder<PlainContext>();
        options
            .UseNpgsql("Host=unused;Database=unused;Username=unused")
            .UseGloamingSaveCoordinator<ProbeContext>(provider);
        await using var plain = new PlainContext(options.Options);

        await Assert.ThrowsAsync<InvalidOperationException>(() => SaveAsync(plain, synchronous));
    }

    [Fact]
    public void Model_AskedForACapability_ReportsOnlyTheOnesItDeclares()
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

        Assert.True(probe.Model.IsSaveCapabilityRequired("probe"));
        Assert.False(probe.Model.IsSaveCapabilityRequired("missing"));
        Assert.False(plain.Model.IsSaveCapabilityRequired("probe"));
        Assert.Equal("AddProbe", probe.Model.FindAnnotation("Gloaming:Requires:probe")?.Value);
    }

    [Fact]
    public void Declaration_OnAMutableModel_ReturnsThatModel()
    {
        var model = new ModelBuilder().Model;

        Assert.Same(model, model.SetSaveCapability("probe", "AddProbe"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capability_WithACachedModel_RunsInTheSavingScopeAndOnlyForDeclaringContexts(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<ProbeContext>(services, "probe", SaveCapabilityPhase.Validate, (provider, _) =>
            provider.GetRequiredService<Counter>().Count++
        );
        AddCallback<PlainContext>(services, "probe", SaveCapabilityPhase.Validate, (_, _) =>
            throw new InvalidOperationException("This model has no requirement.")
        );
        services.AddDbContext<ProbeContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .UseGloamingSaveCoordinator<ProbeContext>(provider)
        );
        services.AddDbContext<PlainContext>(
            (provider, options) =>
                options
                    .UseNpgsql("Host=unused;Database=unused;Username=unused")
                    .UseGloamingSaveCoordinator<PlainContext>(provider)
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
    public async Task Validators_RegisteredAmongPreparations_RunAfterThemAndSeeTheirChanges(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        var trace = new List<string>();
        AddCallback<TrackedContext>(
            services,
            "validate-first",
            SaveCapabilityPhase.Validate,
            (_, context) =>
            {
                Assert.Equal(EntityState.Modified, context.Entry(context.Item).State);
                Assert.Equal(2, context.Item.Value);
                trace.Add("validate-first");
            }
        );
        AddCallback<TrackedContext>(
            services,
            "prepare-first",
            SaveCapabilityPhase.Prepare,
            (_, context) =>
            {
                context.Item.Value = 1;
                trace.Add("prepare-first");
            }
        );
        AddCallback<TrackedContext>(
            services,
            "validate-last",
            SaveCapabilityPhase.Validate,
            (_, _) =>
            {
                trace.Add("validate-last");
                throw new ValidationStopped();
            }
        );
        AddCallback<TrackedContext>(
            services,
            "prepare-last",
            SaveCapabilityPhase.Prepare,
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
    public async Task NestedSave_SwallowedByACapability_FailsTheOuterSaveAndTheNextSave(
        bool synchronous,
        bool nestedSynchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<ProbeContext>(
            services,
            "probe",
            SaveCapabilityPhase.Prepare,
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

    // A rejected validation changes nothing, so, as in native EF, the same context saves again once
    // the cause is fixed: the save coordinator keeps no failure from a rejected validation.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Context_AfterARejectedValidation_CanSaveAgain(bool synchronous)
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<ProbeContext>(services, "probe", SaveCapabilityPhase.Validate, (provider, _) =>
        {
            if (++provider.GetRequiredService<Counter>().Count == 1)
                throw new ValidationStopped();
        });
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ProbeContext>();
        await Assert.ThrowsAsync<ValidationStopped>(() => SaveAsync(database, synchronous));

        // The validator runs again and accepts.
        await SaveAsync(database, synchronous);
        Assert.Equal(2, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SuppressedSave_ByAnEarlierInterceptor_IsRejectedOnlyIfCapabilitiesAreDeclared(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<ProbeContext>(services, "probe", SaveCapabilityPhase.Prepare, (provider, _) =>
            provider.GetRequiredService<Counter>().Count++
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
    public async Task Save_WithTheDeclaredCapabilityRegisteredOnlyForAnotherContext_IsRejected(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        AddCallback<PlainContext>(services, "probe", SaveCapabilityPhase.Validate, (_, _) =>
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

    // Cancellation between bindings stops the save before later capabilities run; the context
    // stays reusable, so the next save runs every binding.
    [Fact]
    public async Task AsyncSave_CancelledByACapability_StopsLaterCapabilitiesAndCanBeRepeated()
    {
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<MissingContext>(
            services,
            "probe",
            SaveCapabilityPhase.Prepare,
            (_, _) => throw new ValidationStopped(),
            (_, _, token) =>
            {
                if (!cancellation.IsCancellationRequested)
                {
                    Assert.Equal(cancellation.Token, token);
                    cancellation.Cancel();
                }

                return Task.CompletedTask;
            }
        );
        AddCallback<MissingContext>(
            services,
            "missing",
            SaveCapabilityPhase.Validate,
            (_, _) => throw new ValidationStopped(),
            (provider, _, _) =>
            {
                provider.GetRequiredService<Counter>().Count++;
                return Task.CompletedTask;
            }
        );
        AddContext<MissingContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<MissingContext>();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            database.SaveChangesAsync(cancellation.Token)
        );
        Assert.Equal(0, scope.ServiceProvider.GetRequiredService<Counter>().Count);

        Assert.Equal(0, await database.SaveChangesAsync(Token));
        Assert.Equal(1, scope.ServiceProvider.GetRequiredService<Counter>().Count);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangeDetection_ForValidatorsReadingEntries_ScansOnceBeforeThemAndIsRestored(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        var scans = new List<string>();
        void Count(object? sender, DetectChangesEventArgs args) => scans.Add("scan");
        AddCallback<TrackedContext>(
            services,
            "prepare-first",
            SaveCapabilityPhase.Prepare,
            (_, context) => context.ChangeTracker.DetectingAllChanges += Count
        );
        AddCallback<TrackedContext>(
            services,
            "prepare-last",
            SaveCapabilityPhase.Prepare,
            (_, context) => context.Item.Value = 3
        );
        AddCallback<TrackedContext>(
            services,
            "validate-first",
            SaveCapabilityPhase.Validate,
            (_, context) =>
            {
                Assert.Equal(
                    EntityState.Modified,
                    Assert.Single(context.ChangeTracker.Entries()).State
                );
                scans.Add("validate-first");
            }
        );
        AddCallback<TrackedContext>(
            services,
            "validate-last",
            SaveCapabilityPhase.Validate,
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
    public async Task Edit_WithAutomaticDetectionOff_IsSeenByValidatorsOnlyAfterTheConsumerDetectsIt(
        bool synchronous
    )
    {
        var services = new ServiceCollection();
        var seen = new List<EntityState>();
        AddCallback<ValidatedContext>(
            services,
            "validate",
            SaveCapabilityPhase.Validate,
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
    public async Task ChangeDetection_WithPreparationsOnly_GetsNoScanFromTheSaveCoordinator(
        bool synchronous,
        bool autoDetect
    )
    {
        var services = new ServiceCollection();
        services.AddScoped<Counter>();
        AddCallback<PreparedContext>(
            services,
            "prepare",
            SaveCapabilityPhase.Prepare,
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
    public async Task ContextLease_SharingOptionsWithOthers_KeepsItsOwnSaveOperation(bool pooled)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int validations = 0;
        var services = new ServiceCollection();
        AddCallback<ProbeContext>(
            services,
            "probe",
            SaveCapabilityPhase.Validate,
            (_, context) =>
            {
                // A swallowed nested save faults this lease's operation.
                if (Interlocked.Increment(ref validations) == 1)
                    Assert.Throws<InvalidOperationException>(() => context.SaveChanges());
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
                .UseGloamingSaveCoordinator<ProbeContext>(provider)
                .AddInterceptors(new SuppressSave());
        if (pooled)
            services.AddPooledDbContextFactory<ProbeContext>(Configure);
        else
            services.AddDbContextFactory<ProbeContext>(Configure);
        await using var provider = services.BuildServiceProvider();
        var contexts = provider.GetRequiredService<IDbContextFactory<ProbeContext>>();

        await using (var failed = contexts.CreateDbContext())
        {
            Assert.Throws<InvalidOperationException>(() => failed.SaveChanges());
            Assert.Throws<InvalidOperationException>(() => failed.SaveChanges());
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

    [Theory]
    [InlineData(SaveCapabilityPhase.Prepare, "another token")]
    [InlineData(SaveCapabilityPhase.Prepare, "statement")]
    [InlineData(SaveCapabilityPhase.Prepare, "statement before its task")]
    [InlineData(SaveCapabilityPhase.Validate, "another token")]
    [InlineData(SaveCapabilityPhase.Validate, "statement")]
    [InlineData(SaveCapabilityPhase.Validate, "statement before its task")]
    public async Task Capability_ReportingTheCancellationItsOwnWay_EndsTheSaveWithTheCallersCancellation(
        SaveCapabilityPhase phase,
        string reported
    )
    {
        using var caller = new CancellationTokenSource();
        Exception failure =
            reported == "another token"
                ? new OperationCanceledException(new CancellationToken(canceled: true))
                : new CancelledStatement();

        var thrown = await FailAfterCancellationAsync(
            phase,
            caller,
            failure,
            beforeItsTask: reported == "statement before its task"
        );

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [InlineData(SaveCapabilityPhase.Prepare)]
    [InlineData(SaveCapabilityPhase.Validate)]
    public async Task Capability_FailingWithoutADatabaseErrorAfterCancellation_EndsTheSaveWithThatFailure(
        SaveCapabilityPhase phase
    )
    {
        using var caller = new CancellationTokenSource();
        var failure = new InvalidOperationException("refused by the consumer");

        Assert.Same(failure, await FailAfterCancellationAsync(phase, caller, failure));
    }

    private static async Task<Exception?> FailAfterCancellationAsync(
        SaveCapabilityPhase phase,
        CancellationTokenSource caller,
        Exception failure,
        bool beforeItsTask = false
    )
    {
        var services = new ServiceCollection();
        AddCallback<ProbeContext>(
            services,
            "probe",
            phase,
            (_, _) => throw new NotSupportedException(),
            (_, _, _) =>
            {
                caller.Cancel();
                return beforeItsTask ? throw failure : Task.FromException(failure);
            }
        );
        AddContext<ProbeContext>(services);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var database = scope.ServiceProvider.GetRequiredService<ProbeContext>();
        return await Record.ExceptionAsync(() => database.SaveChangesAsync(caller.Token));
    }

    private sealed class CancelledStatement() : DbException("Operation cancelled by user.");

    private static void AddContext<TContext>(IServiceCollection services, bool suppress = false)
        where TContext : DbContext =>
        services.AddDbContext<TContext>(
            (provider, options) =>
            {
                options.UseNpgsql("Host=unused;Database=unused;Username=unused");
                if (suppress)
                    options.AddInterceptors(new SuppressSave());

                options.UseGloamingSaveCoordinator<TContext>(provider);
            }
        );

    // Registers a test capability built from callbacks that receive the operation's provider.
    // Native AddScoped keeps every callback, whereas the library's TryAdd keeps one per type.
    private static void AddCallback<TContext>(
        IServiceCollection services,
        string key,
        SaveCapabilityPhase phase,
        Action<IServiceProvider, TContext> run,
        Func<IServiceProvider, TContext, CancellationToken, Task>? runAsync = null
    )
        where TContext : DbContext =>
        services.AddScoped<ISaveCapability<TContext>>(provider => new Callback<TContext>(
            key,
            phase,
            context => run(provider, context),
            runAsync is null ? null : (context, token) => runAsync(provider, context, token)
        ));

    private sealed class Callback<TContext>(
        string key,
        SaveCapabilityPhase phase,
        Action<TContext> run,
        Func<TContext, CancellationToken, Task>? runAsync
    ) : ISaveCapability<TContext>
        where TContext : DbContext
    {
        public string Key => key;

        public SaveCapabilityPhase Phase => phase;

        public void Run(TContext context) => run(context);

        public Task RunAsync(TContext context, CancellationToken cancellationToken)
        {
            if (runAsync is not null)
                return runAsync(context, cancellationToken);

            run(context);
            return Task.CompletedTask;
        }
    }

    // A scoped capability that takes its dependency through its constructor and implements only
    // Run.
    private sealed class CountingProbe(Counter counter) : ISaveCapability<ProbeContext>
    {
        public string Key => "probe";

        public SaveCapabilityPhase Phase => SaveCapabilityPhase.Validate;

        public void Run(ProbeContext context) => counter.Count++;
    }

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
                .HasSaveCapability("validate-first", "AddValidateFirst")
                .HasSaveCapability("validate-last", "AddValidateLast")
                .HasSaveCapability("prepare-first", "AddPrepareFirst")
                .HasSaveCapability("prepare-last", "AddPrepareLast");
        }
    }

    private sealed class ValidatedContext(DbContextOptions<ValidatedContext> options)
        : DbContext(options)
    {
        internal Item Item { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(item => item.Id);
            modelBuilder.HasSaveCapability("validate", "AddValidate");
        }
    }

    private sealed class PreparedContext(DbContextOptions<PreparedContext> options)
        : DbContext(options)
    {
        internal Item Item { get; } = new();

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            modelBuilder.Entity<Item>().HasKey(item => item.Id);
            modelBuilder.HasSaveCapability("prepare", "AddPrepare");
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
            modelBuilder.HasSaveCapability("probe", "AddProbe");
    }

    private sealed class MissingContext(DbContextOptions<MissingContext> options)
        : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder
                .HasSaveCapability("probe", "AddProbe")
                .HasSaveCapability("missing", "AddMissing");
    }

    private sealed class PlainContext(DbContextOptions<PlainContext> options) : DbContext(options);
}
