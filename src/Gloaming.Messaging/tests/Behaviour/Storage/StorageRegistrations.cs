using System.Reflection;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// The registration methods of one storage package that take a table, over the tables of one module.
// Nothing here needs a database.
public abstract class StorageRegistrations
{
    // The storage package under test.
    public abstract Assembly Package { get; }

    // The schema that every database has.
    protected abstract string Schema { get; }

    // One call of each registration method, over the module whose table names start with the
    // prefix.
    public IReadOnlyList<StorageRegistration> Calls<TStore>(string prefix) =>
        Calls<TStore>(role => Table(prefix, role));

    // The same over the table that the function gives for a role, such as "outbox".
    public abstract IReadOnlyList<StorageRegistration> Calls<TStore>(
        Func<string, StorageTable> table
    );

    // The tables that each registration refuses: a null, and names over the identifier limit where
    // the database has one.
    public abstract IReadOnlyList<StorageTable?> InvalidTables { get; }

    // Two names each that the database takes for one table.
    public abstract IReadOnlyList<(
        StorageTable First,
        StorageTable Second
    )> SpellingsOfOneTable { get; }

    // Two names each that look like one table by another database's rule, and are two on this one.
    public abstract IReadOnlyList<(
        StorageTable First,
        StorageTable Second
    )> DifferentTables { get; }

    // The DDL text of the module's tables.
    public string CreateSql(string prefix) => CreateSql(role => Table(prefix, role));

    protected abstract string CreateSql(Func<string, StorageTable> table);

    public abstract void AddDispatcher<TStore, TPublisher>(
        IServiceCollection services,
        StorageTable table,
        OutboxDispatchOptions options
    )
        where TPublisher : class, IMessagePublisher;

    public abstract void AddProcessor<TStore>(
        IServiceCollection services,
        StorageTable table,
        TimeSpan retryDelay
    );

    private StorageTable Table(string prefix, string role) => new(Schema, $"{prefix}_{role}");

    // A workflow is registered for its start input and state, so each module has its own.
    protected static WorkflowDefinition<Start<TStore>, State<TStore>> Definition<TStore>() =>
        new WorkflowBuilder<Start<TStore>, State<TStore>>("order", 1, new())
            .StartWith(new NeverStarted<TStore>())
            .Build();

    protected static OutboxDispatchOptions Dispatch { get; } =
        new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero };

    protected sealed record Start<TStore>;

    protected sealed record State<TStore>;

    private sealed class NeverStarted<TStore> : IWorkflowStartHandler<Start<TStore>, State<TStore>>
    {
        public WorkflowTurn<State<TStore>> Handle(WorkflowContext context, Start<TStore> input) =>
            throw new NotSupportedException();
    }
}
