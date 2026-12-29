using System.Text.Json;
using Gloaming.Messaging;
using Gloaming.Messaging.Sqlite;
using Gloaming.Samples.Messaging.FirstOutbox;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

string connectionString = $"Data Source={Path.Combine(AppContext.BaseDirectory, "shop.db")}";
var outboxTable = new StorageTable("main", "outbox");

await using var database = new ShopDbContext(connectionString);

// An application copies this DDL into a migration of its own instead.
if (await database.Database.EnsureCreatedAsync())
    await database.Database.ExecuteSqlRawAsync(
        SqliteMessagingSchema.CreateOutboxTableSql(outboxTable)
    );

// The root README shows this region; eng/repository/readme-example.test.ts holds the two equal.
#region README example
var outbox = new SqliteOutbox<ShopDbContext>(outboxTable);
var order = new Order { Id = Guid.NewGuid(), Quantity = 3 };
var message = OutgoingMessage.FromPayload(
    messageId: Guid.NewGuid(),
    routeKey: "orders",
    messageName: "order-placed",
    schemaVersion: 1,
    payload: new { order.Id, order.Quantity },
    serializerOptions: JsonSerializerOptions.Web
);

// Your transaction: the order and its message are committed together, or neither is.
await using (var transaction = await database.Database.BeginTransactionAsync())
{
    database.Add(order);
    await database.SaveChangesAsync();
    await outbox.EnqueueAsync(transaction.GetDbTransaction(), message);
    await transaction.CommitAsync();
}

// Later, usually in a worker: claim one message, call your publisher, record the outcome.
var dispatcher = new SqliteOutboxDispatcher<ShopDbContext>(
    outboxTable,
    new ConsolePublisher(),
    new OutboxDispatchOptions()
);
await using var connection = new SqliteConnection(connectionString);
await connection.OpenAsync();
OutboxDispatchResult result = await dispatcher.DispatchAsync(connection, batchSize: 1);
#endregion

Console.WriteLine(result);
