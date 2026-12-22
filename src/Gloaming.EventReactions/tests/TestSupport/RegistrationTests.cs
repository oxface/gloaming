using Gloaming.EventReactions;
using Gloaming.EventReactions.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.EventReactions.TestSupport;

// Registration on each database's EF provider; no database is opened.
public abstract class RegistrationTests(TestDatabase database)
{
    private sealed class FirstModule { }

    private sealed class SecondModule { }

    private sealed class FirstContext(DbContextOptions<FirstContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ConfigureEventReactions();
    }

    private sealed class SecondContext(DbContextOptions<SecondContext> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder) =>
            modelBuilder.ConfigureEventReactions();
    }

    // Its model omits ConfigureEventReactions, so no save would dispatch its events.
    private sealed class UnconfiguredContext(DbContextOptions<UnconfiguredContext> options)
        : DbContext(options);

    private void AddContext<TContext>(IServiceCollection services)
        where TContext : DbContext =>
        services.AddDbContext<TContext>(options =>
            database.Use(options, database.UnreachableConnection)
        );

    private sealed record RaisedFact;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SecondRegistration_ForOneContext_IsRejectedWithoutChangingServices(bool sameTag)
    {
        var services = new ServiceCollection();
        AddContext<FirstContext>(services);
        services.AddScoped<List<string>>();
        services.AddEventReactions<FirstContext, FirstModule>(events =>
            events.AddReaction<RaisedFact, FirstRecorder>()
        );
        var snapshot = services.ToArray();
        bool configured = false;

        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            if (sameTag)
                services.AddEventReactions<FirstContext, FirstModule>(_ => configured = true);
            else
                services.AddEventReactions<FirstContext, SecondModule>(_ => configured = true);
        });

        Assert.Contains(nameof(FirstContext), error.Message, StringComparison.Ordinal);
        Assert.False(configured);
        Assert.Equal(snapshot, services.ToArray());
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var operation = provider.CreateScope();
        operation
            .ServiceProvider.GetRequiredService<IEventSink<FirstModule>>()
            .Raise(new RaisedFact());
        operation
            .ServiceProvider.GetRequiredService<EventReactionDispatcher<FirstModule>>()
            .Dispatch(new NoSources());
        Assert.Equal(["first"], operation.ServiceProvider.GetRequiredService<List<string>>());
        Assert.Null(operation.ServiceProvider.GetService<IEventSink<SecondModule>>());
    }

    [Fact]
    public void ModuleTag_ReusedForAnotherContext_IsRejectedWithoutChangingServices()
    {
        var services = new ServiceCollection();
        services.AddEventReactions<FirstContext, FirstModule>(_ => { });
        var snapshot = services.ToArray();
        bool configured = false;

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddEventReactions<SecondContext, FirstModule>(_ => configured = true)
        );

        Assert.Contains(nameof(FirstModule), error.Message, StringComparison.Ordinal);
        Assert.False(configured);
        Assert.Equal(snapshot, services.ToArray());
    }

    [Fact]
    public void KeyedDispatcher_BesideAContextRegistration_StaysSeparate()
    {
        var services = new ServiceCollection();
        var keyed = new EventReactionDispatcher<FirstModule>(new(), new());
        services.AddKeyedSingleton("manual", keyed);

        services.AddEventReactions<FirstContext, FirstModule>(_ => { });

        using var provider = services.BuildServiceProvider();
        using var operation = provider.CreateScope();
        Assert.Same(
            keyed,
            operation.ServiceProvider.GetRequiredKeyedService<EventReactionDispatcher<FirstModule>>(
                "manual"
            )
        );
        Assert.NotSame(
            keyed,
            operation.ServiceProvider.GetRequiredService<EventReactionDispatcher<FirstModule>>()
        );
    }

    [Fact]
    public async Task SinksAndHandlers_ForTwoModules_AreSeparateAndScopedToTheOperation()
    {
        var services = new ServiceCollection();
        AddContext<FirstContext>(services);
        AddContext<SecondContext>(services);
        services.AddScoped<List<string>>();
        int resolutions = 0;
        // Native DI constructs the reaction; AddReaction keeps an existing registration.
        services.AddScoped(provider =>
        {
            resolutions++;
            return new FirstRecorder(provider.GetRequiredService<List<string>>());
        });
        services.AddEventReactions<FirstContext, FirstModule>(events =>
            events.AddReaction<RaisedFact, FirstRecorder>()
        );
        services.AddEventReactions<SecondContext, SecondModule>(events =>
            events.AddReaction<RaisedFact, SecondRecorder>()
        );
        await using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        await using var operation = provider.CreateAsyncScope();
        var first = operation.ServiceProvider.GetRequiredService<
            EventReactionDispatcher<FirstModule>
        >();
        var second = operation.ServiceProvider.GetRequiredService<
            EventReactionDispatcher<SecondModule>
        >();
        operation
            .ServiceProvider.GetRequiredService<IEventSink<FirstModule>>()
            .Raise(new RaisedFact());
        Assert.Equal(0, resolutions);
        Assert.Equal(1, first.PendingCount);
        Assert.Equal(0, second.PendingCount);
        first.Dispatch(new NoSources());
        first.Dispatch(new NoSources());
        Assert.Equal(1, resolutions);
        Assert.Equal(["first"], operation.ServiceProvider.GetRequiredService<List<string>>());
        operation
            .ServiceProvider.GetRequiredService<IEventSink<SecondModule>>()
            .Raise(new RaisedFact());
        second.Dispatch(new NoSources());
        Assert.Equal(
            ["first", "second"],
            operation.ServiceProvider.GetRequiredService<List<string>>()
        );

        await using var fresh = provider.CreateAsyncScope();
        Assert.Equal(
            0,
            fresh
                .ServiceProvider.GetRequiredService<EventReactionDispatcher<FirstModule>>()
                .PendingCount
        );
        Assert.Empty(fresh.ServiceProvider.GetRequiredService<List<string>>());
    }

    [Fact]
    public void RaisedEvent_WhenTheModelOmitsEventReactions_IsRejected()
    {
        var services = new ServiceCollection();
        AddContext<UnconfiguredContext>(services);
        services.AddScoped<List<string>>();
        services.AddEventReactions<UnconfiguredContext, FirstModule>(events =>
            events.AddReaction<RaisedFact, FirstRecorder>()
        );
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );
        using var operation = provider.CreateScope();
        var sink = operation.ServiceProvider.GetRequiredService<IEventSink<FirstModule>>();

        Assert.Equal(
            "Call ConfigureEventReactions in UnconfiguredContext's model; without it no save dispatches the events raised for FirstModule.",
            Assert.Throws<InvalidOperationException>(() => sink.Raise(new RaisedFact())).Message
        );
        Assert.Equal(
            0,
            operation
                .ServiceProvider.GetRequiredService<EventReactionDispatcher<FirstModule>>()
                .PendingCount
        );
    }

    [Fact]
    public void Reaction_AddedTwiceInOneRegistration_IsRejected()
    {
        var services = new ServiceCollection();
        services.AddScoped<List<string>>();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddEventReactions<FirstContext, FirstModule>(events =>
            {
                events.AddReaction<RaisedFact, FirstRecorder>();
                events.AddReaction<RaisedFact, FirstRecorder>();
            })
        );

        Assert.Equal(
            "FirstRecorder already reacts to RaisedFact in this registration.",
            error.Message
        );
    }

    private abstract class Recorder(string name, List<string> trace)
        : IEventReaction<RaisedFact>,
            ISynchronousEventReaction<RaisedFact>
    {
        public void Handle(RaisedFact fact) => trace.Add(name);

        public Task HandleAsync(RaisedFact fact, CancellationToken cancellationToken)
        {
            Handle(fact);
            return Task.CompletedTask;
        }
    }

    private sealed class FirstRecorder(List<string> trace) : Recorder("first", trace);

    private sealed class SecondRecorder(List<string> trace) : Recorder("second", trace);

    private sealed class NoSources : IPendingEventSource
    {
        public IEnumerable<PendingEvents> Collect() => [];
    }
}
