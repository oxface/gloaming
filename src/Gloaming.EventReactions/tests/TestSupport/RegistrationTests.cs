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
    public void AdditionalRegistrationForOneContextIsRejectedBeforeChangingServices(bool sameTag)
    {
        var services = new ServiceCollection();
        AddContext<FirstContext>(services);
        services.AddScoped<List<string>>();
        services.AddEventReactions<FirstContext, FirstModule>(events =>
            events.AddReaction<RaisedFact, Recorder>(provider =>
                new("first", provider.GetRequiredService<List<string>>())
            )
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
            .Dispatch(() => []);
        Assert.Equal(["first"], operation.ServiceProvider.GetRequiredService<List<string>>());
        Assert.Null(operation.ServiceProvider.GetService<IEventSink<SecondModule>>());
    }

    [Fact]
    public void ReusingModuleTagForAnotherContextIsRejectedBeforeChangingServices()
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
    public void UnkeyedContextRegistrationCanCoexistWithAKeyedDispatcher()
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
    public async Task RegisteredSinksAndHandlerInstancesAreModuleQualifiedAndOperationScoped()
    {
        var services = new ServiceCollection();
        AddContext<FirstContext>(services);
        AddContext<SecondContext>(services);
        services.AddScoped<List<string>>();
        int resolutions = 0;
        services.AddEventReactions<FirstContext, FirstModule>(events =>
            events.AddReaction<RaisedFact, Recorder>(provider =>
            {
                resolutions++;
                return new("first", provider.GetRequiredService<List<string>>());
            })
        );
        services.AddEventReactions<SecondContext, SecondModule>(events =>
            events.AddReaction<RaisedFact, Recorder>(provider =>
                new("second", provider.GetRequiredService<List<string>>())
            )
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
        first.Dispatch(() => []);
        first.Dispatch(() => []);
        Assert.Equal(1, resolutions);
        Assert.Equal(["first"], operation.ServiceProvider.GetRequiredService<List<string>>());
        operation
            .ServiceProvider.GetRequiredService<IEventSink<SecondModule>>()
            .Raise(new RaisedFact());
        second.Dispatch(() => []);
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
    public void ARaiseForAContextWhoseModelOmitsEventReactionsFails()
    {
        var services = new ServiceCollection();
        AddContext<UnconfiguredContext>(services);
        services.AddScoped<List<string>>();
        services.AddEventReactions<UnconfiguredContext, FirstModule>(events =>
            events.AddReaction<RaisedFact, Recorder>(provider =>
                new("first", provider.GetRequiredService<List<string>>())
            )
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ARepeatedReactionIsRejectedAtRegistration(bool factory)
    {
        var services = new ServiceCollection();
        services.AddScoped<List<string>>();

        var error = Assert.Throws<InvalidOperationException>(() =>
            services.AddEventReactions<FirstContext, FirstModule>(events =>
            {
                events.AddReaction<RaisedFact, Recorder>(provider =>
                    new("first", provider.GetRequiredService<List<string>>())
                );
                if (factory)
                    events.AddReaction<RaisedFact, Recorder>(provider =>
                        new("again", provider.GetRequiredService<List<string>>())
                    );
                else
                    events.AddReaction<RaisedFact, Recorder>();
            })
        );

        Assert.Equal("Recorder already reacts to RaisedFact in this registration.", error.Message);
    }

    private sealed class Recorder(string name, List<string> trace)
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
}
