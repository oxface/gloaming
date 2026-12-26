using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using Npgsql;

namespace Gloaming.Messaging.TestSupport;

// Records the statements one proof database receives, so a proof can ask PostgreSQL how it plans
// the library's own SQL. Native library commands bypass EF interceptors; Npgsql's activities
// see them. Each proof database has its own name, so parallel proofs don't leak in.
public sealed class PostgresStatements : IDisposable
{
    private readonly string _database;
    private readonly ConcurrentQueue<string> _sent = new();
    private readonly ActivityListener _listener;

    public PostgresStatements(string connection, Action<string>? onSent = null)
    {
        _database = new NpgsqlConnectionStringBuilder(connection).Database!;
        _listener = new ActivityListener
        {
            ShouldListenTo = source => source.Name == "Npgsql",
            Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                ActivitySamplingResult.AllDataAndRecorded,
            // The activity stops after the statement's reader is disposed, so a callback runs
            // before the caller's next step.
            ActivityStopped = activity =>
            {
                if (
                    activity.GetTagItem("db.namespace") as string == _database
                    && (activity.GetTagItem("db.query.text") ?? activity.GetTagItem("db.statement"))
                        is string text
                )
                {
                    _sent.Enqueue(text);
                    onSent?.Invoke(text);
                }
            },
        };
        ActivitySource.AddActivityListener(_listener);
    }

    // Every recorded statement, in the order the activities stopped.
    public IReadOnlyCollection<string> All => _sent;

    // The one recorded statement that contains the fragment.
    public string Sent(string fragment) =>
        Assert.Single(_sent, text => text.Contains(fragment, StringComparison.Ordinal));

    public void Dispose() => _listener.Dispose();

    // EXPLAIN ANALYZE runs the statement, so it runs in a transaction that is rolled back.
    // Sequential scans are discouraged, to show which index can serve the statement at all.
    // Each index node carries its catalog definition, so a proof can name the shape it expects.
    public static async Task<PlanNode[]> PlanAsync(
        string connection,
        string statement,
        IReadOnlyDictionary<string, object> parameters,
        CancellationToken cancellationToken
    )
    {
        await using var session = new NpgsqlConnection(connection);
        await session.OpenAsync(cancellationToken);
        await using var transaction = await session.BeginTransactionAsync(cancellationToken);
        await using (var setting = new NpgsqlCommand("SET LOCAL enable_seqscan = off", session))
            await setting.ExecuteNonQueryAsync(cancellationToken);

        string plan;
        await using (
            var command = new NpgsqlCommand("EXPLAIN (ANALYZE, FORMAT JSON) " + statement, session)
        )
        {
            foreach (var (name, value) in parameters)
                command.Parameters.AddWithValue(name, value);

            plan = (string)(await command.ExecuteScalarAsync(cancellationToken))!;
        }

        await transaction.RollbackAsync(cancellationToken);
        using var document = JsonDocument.Parse(plan);
        var nodes = new List<PlanNode>();
        Collect(document.RootElement[0].GetProperty("Plan"), nodes);
        for (int i = 0; i < nodes.Count; i++)
            if (nodes[i].Index is { } index)
                nodes[i] = nodes[i] with
                {
                    IndexDefinition = await DefinitionAsync(session, index, cancellationToken),
                };

        return [.. nodes];
    }

    private static async Task<string?> DefinitionAsync(
        NpgsqlConnection session,
        string index,
        CancellationToken cancellationToken
    )
    {
        await using var command = new NpgsqlCommand(
            "SELECT indexdef FROM pg_indexes WHERE indexname = @index",
            session
        );
        command.Parameters.AddWithValue("index", index);
        return (string?)await command.ExecuteScalarAsync(cancellationToken);
    }

    private static void Collect(JsonElement node, List<PlanNode> nodes)
    {
        nodes.Add(
            new(
                node.GetProperty("Node Type").GetString()!,
                Text(node, "Index Name"),
                null,
                Text(node, "Index Cond"),
                node.TryGetProperty("Rows Removed by Filter", out var removed)
                    ? removed.GetDouble()
                    : 0
            )
        );
        if (node.TryGetProperty("Plans", out var children))
            foreach (var child in children.EnumerateArray())
                Collect(child, nodes);
    }

    private static string? Text(JsonElement node, string name) =>
        node.TryGetProperty(name, out var value) ? value.GetString() : null;
}

public sealed record PlanNode(
    string Type,
    string? Index,
    string? IndexDefinition,
    string? IndexCondition,
    double RowsRemovedByFilter
);
