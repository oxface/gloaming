using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.WorkflowBehaviour;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowPostgres.Tests;

public sealed class RegistrationTests
{
    [Fact]
    public void ScopedRunnersShareTheDefinitionBuiltOnceAtRegistration()
    {
        var builds = 0;
        WorkflowDefinition<SetupWorkspace, WorkspaceState> Define()
        {
            builds++;
            return new WorkspaceMethods().Define();
        }

        var services = new ServiceCollection();
        services.AddDbContext<WorkflowDatabase>(options =>
            options.UseNpgsql("Host=unused;Database=unused;Username=unused")
        );
        services.AddPostgresOutbox<WorkflowDatabase>(new StorageTable("operations", "outgoing"));
        services.AddWorkflow<WorkflowDatabase, SetupWorkspace, WorkspaceState>(Define());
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
}
