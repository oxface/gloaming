using System.Data;
using System.Data.Common;
using System.Security.Cryptography;
using System.Text.Json;
using Gloaming.Messaging;

namespace MessagingThroughput;

// The producer side of an application: one business row and its messages in one transaction, with
// ADO.NET.
internal static class Producing
{
    private static readonly string[] Bodies =
    [
        .. Enumerable
            .Range(0, 256)
            .Select(_ => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(448))),
    ];

    // About 960 bytes of JSON.
    public static OutgoingMessage Message(Guid order) =>
        OutgoingMessage.FromPayload(
            Guid.NewGuid(),
            Db.Route,
            "orders.placed",
            1,
            new { orderId = order, body = Bodies[Random.Shared.Next(Bodies.Length)] },
            JsonSerializerOptions.Web
        );

    public static void Add(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    // Returns the milliseconds of the whole transaction and of its commit, and when the commit
    // returned.
    public static async Task<(double Whole, double Commit, long At)> PlaceAsync(
        Db db,
        IOutbox<Store> outbox,
        OutgoingMessage[] messages,
        Guid order,
        CancellationToken token
    )
    {
        long start = System.Diagnostics.Stopwatch.GetTimestamp();
        await using var connection = db.Create();
        await connection.OpenAsync(token);
        await using var transaction = await connection.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            token
        );
        await using (var insert = connection.CreateCommand())
        {
            insert.Transaction = transaction;
            insert.CommandText = "INSERT INTO bench.orders (id, amount) VALUES (@id, @amount)";
            Add(insert, "id", order);
            Add(insert, "amount", 12.5m);
            await insert.ExecuteNonQueryAsync(token);
        }

        foreach (var message in messages)
            await outbox.EnqueueAsync(transaction, message, token);
        long commit = System.Diagnostics.Stopwatch.GetTimestamp();
        await transaction.CommitAsync(CancellationToken.None);
        long end = System.Diagnostics.Stopwatch.GetTimestamp();
        return (
            System.Diagnostics.Stopwatch.GetElapsedTime(start, end).TotalMilliseconds,
            System.Diagnostics.Stopwatch.GetElapsedTime(commit, end).TotalMilliseconds,
            end
        );
    }
}
