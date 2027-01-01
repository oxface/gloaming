using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.WorkflowBehaviour;

// What one database supplies to the shared workflow classes: its EF provider, and its Messaging
// storage package's workflow, outbox, intake and processing step over provided tables.
public abstract class WorkflowHarness(TestDatabase provider, string messagingSchema = "operations")
{
    public TestDatabase Provider => provider;

    public StorageTable Processes { get; } = new(messagingSchema, "processes");

    public StorageTable Outbox { get; } = new(messagingSchema, "outgoing");

    public StorageTable Inbox { get; } = new(messagingSchema, "incoming");

    // The storage package's DDL for the three tables, as the consumer's migration runs it.
    public abstract string MessagingTablesSql { get; }

    // Gives the context of this harness's provider an execution strategy with that many retries.
    public abstract void SetRetries(DbContextOptionsBuilder options, int maxRetryCount);

    public abstract IWorkflow<TStart, TState> CreateWorkflow<TStore, TStart, TState>(
        WorkflowDefinition<TStart, TState> definition
    )
        where TStart : class
        where TState : class;

    // Registers the outbox, intake and a processing step with a one-millisecond retry delay.
    public abstract IServiceCollection AddMessaging<TStore>(IServiceCollection services);

    public abstract IServiceCollection AddWorkflow<TStore, TStart, TState>(
        IServiceCollection services,
        WorkflowDefinition<TStart, TState> definition
    )
        where TStart : class
        where TState : class;

    // Waits until the competitor waits for the open transaction, where the database shows it.
    public virtual async Task WaitUntilBlocked(string connection, Task competitor)
    {
        await provider.WaitForBlockedSessionAsync(
            connection,
            TestContext.Current.CancellationToken
        );
        Assert.False(competitor.IsCompleted);
    }
}
