using System.Reflection;
using Gloaming.Agents.EntityFrameworkCore;
using Gloaming.Agents.Workflows.EntityFrameworkCore;
using Gloaming.Conversations.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Agents.Tests;

// The service of each package that opens its store: its registration, and an Open that takes what the
// store's constructor takes. No database is opened.
public sealed class StoreRegistrationTests
{
    private const string Unused = "Host=unused;Database=unused;Username=unused";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string> Stores => new("history", "checkpoints", "transcript");

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task Service_ResolvedInTwoScopes_IsOneInstancePerScope(string store)
    {
        var services = Factories();
        Add<SalesContext>(services, store);
        await using var provider = Build(services);
        await using var first = provider.CreateAsyncScope();
        await using var second = provider.CreateAsyncScope();
        var type = Service<SalesContext>(store);

        object resolved = first.ServiceProvider.GetRequiredService(type);

        Assert.Same(resolved, first.ServiceProvider.GetRequiredService(type));
        Assert.NotSame(resolved, second.ServiceProvider.GetRequiredService(type));
        Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService(type));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public void Registration_Repeated_AddsNothing(string store)
    {
        var services = new ServiceCollection();
        Add<SalesContext>(services, store);
        var registered = services.ToArray();

        Add<SalesContext>(services, store);

        Assert.Equal(registered, services);
        Assert.Equal(Service<SalesContext>(store), Assert.Single(registered).ServiceType);
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task Registrations_ForTwoContexts_StayApart(string store)
    {
        var one = Factories();
        Add<SalesContext>(one, store);
        var both = Factories();
        Add<SalesContext>(both, store);
        Add<SupportContext>(both, store);
        await using var single = Build(one);
        await using var dual = Build(both);
        await using var alone = single.CreateAsyncScope();
        await using var scope = dual.CreateAsyncScope();

        Assert.Null(alone.ServiceProvider.GetService(Service<SupportContext>(store)));
        Assert.NotNull(scope.ServiceProvider.GetService(Service<SalesContext>(store)));
        Assert.NotNull(scope.ServiceProvider.GetService(Service<SupportContext>(store)));
    }

    [Theory]
    [MemberData(nameof(Stores))]
    public async Task Service_WithoutAContextFactory_FailsToResolveNamingTheFactory(string store)
    {
        var services = new ServiceCollection();
        services.AddDbContext<SalesContext>(options => options.UseNpgsql(Unused));
        Add<SalesContext>(services, store);
        await using var provider = services.BuildServiceProvider(validateScopes: true);
        await using var scope = provider.CreateAsyncScope();

        var refusal = Assert.Throws<InvalidOperationException>(() =>
            scope.ServiceProvider.GetRequiredService(Service<SalesContext>(store))
        );

        Assert.Contains(typeof(IDbContextFactory<SalesContext>).ToString(), refusal.Message);
    }

    // A parameter that a constructor gets later belongs in Open too.
    [Theory]
    [MemberData(nameof(Stores))]
    public void Open_BesideTheStoresConstructor_TakesTheSameParameters(string store)
    {
        var open = Service<SalesContext>(store).GetMethod("Open")!;
        var constructor = Assert.Single(open.ReturnType.GetConstructors()).GetParameters();

        Assert.Equal(
            [typeof(SalesContext), typeof(IDbContextFactory<SalesContext>)],
            constructor.Take(2).Select(parameter => parameter.ParameterType)
        );
        Assert.Equal(constructor.Skip(2).Select(Shape), open.GetParameters().Select(Shape));

        static (string?, Type, bool, object?) Shape(ParameterInfo parameter) =>
            (
                parameter.Name,
                parameter.ParameterType,
                parameter.HasDefaultValue,
                parameter.DefaultValue
            );
    }

    [Fact]
    public async Task Open_WithARefusedArgument_NamesTheParameterOfTheCall()
    {
        var services = Factories();
        foreach (string store in new[] { "history", "checkpoints", "transcript" })
            Add<SalesContext>(services, store);
        await using var provider = Build(services);
        await using var scope = provider.CreateAsyncScope();
        var history = scope.ServiceProvider.GetRequiredService<AgentHistory<SalesContext>>();
        var checkpoints = scope.ServiceProvider.GetRequiredService<
            AgentCheckpoints<SalesContext>
        >();
        var transcripts = scope.ServiceProvider.GetRequiredService<
            ConversationTranscripts<SalesContext>
        >();

        Assert.Throws<ArgumentException>("partitionKey", () => history.Open(" ", "order", "agent"));
        Assert.Throws<ArgumentException>("conversationKey", () => history.Open("p", " ", "agent"));
        Assert.Throws<ArgumentException>("agentKey", () => history.Open("p", "order", " "));
        Assert.Throws<ArgumentOutOfRangeException>("maxSnapshotBytes", () =>
            history.Open("p", "order", "agent", maxSnapshotBytes: 0)
        );
        Assert.Throws<ArgumentException>("partitionKey", () =>
            checkpoints.Open(" ", "order", cancellationToken: Token)
        );
        Assert.Throws<ArgumentException>("conversationKey", () =>
            checkpoints.Open("p", " ", cancellationToken: Token)
        );
        Assert.Throws<ArgumentOutOfRangeException>("maxCheckpointBytes", () =>
            checkpoints.Open("p", "order", maxCheckpointBytes: 0, cancellationToken: Token)
        );
        Assert.Throws<ArgumentException>("partitionKey", () => transcripts.Open(" ", "order"));
        Assert.Throws<ArgumentException>("conversationKey", () => transcripts.Open("p", " "));
        Assert.Throws<ArgumentOutOfRangeException>("maxPayloadBytes", () =>
            transcripts.Open("p", "order", maxPayloadBytes: 0)
        );
    }

    // Both contexts with a scoped factory, and no store.
    private static ServiceCollection Factories()
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<SalesContext>(
            options => options.UseNpgsql(Unused),
            ServiceLifetime.Scoped
        );
        services.AddDbContextFactory<SupportContext>(
            options => options.UseNpgsql(Unused),
            ServiceLifetime.Scoped
        );
        return services;
    }

    private static ServiceProvider Build(ServiceCollection services) =>
        services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

    private static void Add<TContext>(ServiceCollection services, string store)
        where TContext : DbContext
    {
        var returned = store switch
        {
            "history" => services.AddAgentHistory<TContext>(),
            "checkpoints" => services.AddAgentCheckpoints<TContext>(),
            _ => services.AddConversationTranscript<TContext>(),
        };
        Assert.Same(services, returned);
    }

    private static Type Service<TContext>(string store)
        where TContext : DbContext =>
        store switch
        {
            "history" => typeof(AgentHistory<TContext>),
            "checkpoints" => typeof(AgentCheckpoints<TContext>),
            _ => typeof(ConversationTranscripts<TContext>),
        };

    private sealed class SalesContext(DbContextOptions<SalesContext> options) : DbContext(options);

    private sealed class SupportContext(DbContextOptions<SupportContext> options)
        : DbContext(options);
}
