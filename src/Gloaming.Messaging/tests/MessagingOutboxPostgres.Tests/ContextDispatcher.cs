using Gloaming.Messaging.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.OutboxPostgres.Tests;

// The registered dispatcher bound to the context it was built from: each call dispatches one
// message on that context's connection, opening it through EF first, as the EF adapter's worker body does.
internal sealed class ContextDispatcher<TContext>(
    TContext database,
    IOutboxDispatcher<TContext> dispatcher
)
    where TContext : DbContext
{
    internal IOutboxDispatcher<TContext> Inner => dispatcher;

    internal async Task<OutboxDispatchResult> DispatchOneAsync(CancellationToken cancellationToken)
    {
        var connection = database.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
            await database.OpenDispatchConnectionAsync(cancellationToken);
        return await dispatcher.DispatchAsync(connection, 1, cancellationToken);
    }
}
