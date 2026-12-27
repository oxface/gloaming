using System.Data.Common;
using System.Reflection;

namespace Gloaming.Messaging.StorageBehaviour;

// One database's part of the suite over registered storage: a fresh database, and the tables of a
// module with every registration method that takes one.
public abstract class RegisteredStorageHarness : IAsyncDisposable
{
    public abstract DbConnection Connection { get; }

    // The storage package under test.
    public abstract Assembly Package { get; }

    // Each registration method of the package, over the module whose table names start with the
    // prefix.
    public abstract IReadOnlyList<StorageRegistration> Registrations<TStore>(string prefix);

    // The DDL text of the module's tables.
    public abstract string CreateSql(string prefix);

    // Begins a transaction with SQL text, as a migration script does.
    public virtual string BeginSql => "BEGIN";

    public abstract ValueTask DisposeAsync();

    public async Task ExecuteAsync(string sql)
    {
        await using var command = Connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
    }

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
