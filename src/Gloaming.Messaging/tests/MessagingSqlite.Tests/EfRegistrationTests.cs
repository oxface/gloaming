using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.WorkflowBehaviour;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.Sqlite.Tests;

public sealed class EfRegistrationTests
{
    [Fact]
    public void Runner_ResolvedFromDependencyInjection_IsOnePerScope()
    {
        var builds = 0;
        WorkflowDefinition<SetupWorkspace, WorkspaceState> Define()
        {
            builds++;
            return new WorkspaceMethods().Define();
        }

        var services = new ServiceCollection();
        services.AddSqliteOutbox<WorkflowDatabase>(new StorageTable("main", "outgoing"));
        services.AddSqliteWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(
            new StorageTable("main", "processes"),
            Define()
        );
        using var provider = services.BuildServiceProvider(
            new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
        );

        using var first = provider.CreateScope();
        using var second = provider.CreateScope();
        Assert.Same(
            first.ServiceProvider.GetRequiredService<IWorkflow<SetupWorkspace, WorkspaceState>>(),
            first.ServiceProvider.GetRequiredService<IWorkflow<SetupWorkspace, WorkspaceState>>()
        );
        Assert.NotSame(
            first.ServiceProvider.GetRequiredService<IWorkflow<SetupWorkspace, WorkspaceState>>(),
            second.ServiceProvider.GetRequiredService<IWorkflow<SetupWorkspace, WorkspaceState>>()
        );
        Assert.Equal(1, builds);
    }

    [Fact]
    public void OutboxConnectionSource_Registered_IsTheScopedEfSourceOfTheContext()
    {
        var services = new ServiceCollection();

        services.AddEfOutboxConnectionSource<WorkflowDatabase>();

        var registered = Assert.Single(services);
        Assert.Equal(typeof(IOutboxConnectionSource<WorkflowDatabase>), registered.ServiceType);
        Assert.Equal(
            typeof(EfOutboxConnectionSource<WorkflowDatabase>),
            registered.ImplementationType
        );
        Assert.Equal(ServiceLifetime.Scoped, registered.Lifetime);
    }

    [Fact]
    public void InboxTransactionSource_Registered_IsTheScopedEfSourceOfTheContextWithItsJoin()
    {
        var services = new ServiceCollection();

        services.AddEfInboxTransactionSource<WorkflowDatabase>();

        Assert.Equal(
            [
                (
                    typeof(IInboxTransactionSource<WorkflowDatabase>),
                    typeof(EfInboxTransactionSource<WorkflowDatabase>),
                    ServiceLifetime.Scoped
                ),
                (
                    typeof(IInboxTransactionJoin<WorkflowDatabase>),
                    typeof(EfInboxTransactionJoin<WorkflowDatabase>),
                    ServiceLifetime.Scoped
                ),
            ],
            services.Select(item => (item.ServiceType, item.ImplementationType, item.Lifetime))
        );
    }

    [Fact]
    public void EfSources_RegisteredTwiceForOneContext_AreRegisteredOnce()
    {
        var services = new ServiceCollection();
        services
            .AddEfOutboxConnectionSource<WorkflowDatabase>()
            .AddEfInboxTransactionSource<WorkflowDatabase>();
        ServiceDescriptor[] registered = [.. services];

        services
            .AddEfOutboxConnectionSource<WorkflowDatabase>()
            .AddEfInboxTransactionSource<WorkflowDatabase>();

        Assert.Equal(registered, services);
    }

    [Fact]
    public void EfSources_AfterAnotherSourceForTheContext_LeaveItRegistered()
    {
        var services = new ServiceCollection()
            .AddScoped<IOutboxConnectionSource<WorkflowDatabase>, OwnSource>()
            .AddScoped<IInboxTransactionSource<WorkflowDatabase>, OwnSource>()
            .AddScoped<IInboxTransactionJoin<WorkflowDatabase>, OwnSource>();
        ServiceDescriptor[] registered = [.. services];

        services
            .AddEfOutboxConnectionSource<WorkflowDatabase>()
            .AddEfInboxTransactionSource<WorkflowDatabase>();

        Assert.Equal(registered, services);
    }

    [Fact]
    public void EfSources_WithoutAServiceCollection_AreRefused()
    {
        IServiceCollection services = null!;

        Assert.Throws<ArgumentNullException>("services", () =>
            services.AddEfOutboxConnectionSource<WorkflowDatabase>()
        );
        Assert.Throws<ArgumentNullException>("services", () =>
            services.AddEfInboxTransactionSource<WorkflowDatabase>()
        );
    }

    private sealed class OwnSource
        : IOutboxConnectionSource<WorkflowDatabase>,
            IInboxTransactionSource<WorkflowDatabase>,
            IInboxTransactionJoin<WorkflowDatabase>
    {
        public Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task JoinAsync(InboxDelivery delivery, CancellationToken cancellationToken) =>
            throw new NotSupportedException();
    }
}
