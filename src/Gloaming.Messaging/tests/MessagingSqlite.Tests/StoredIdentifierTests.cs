using System.Text.RegularExpressions;
using Gloaming.Messaging.StorageBehaviour;
using Microsoft.Data.Sqlite;

namespace Gloaming.Messaging.Sqlite.Tests;

// SQLite has no identifier type: a column holds whatever text a writer gives it, and the stores
// find a row by the text they write themselves. PostgreSQL's uuid and SQL Server's uniqueidentifier
// compare values, so only SQLite's tables need to refuse another form.
public sealed partial class StoredIdentifierTests : IAsyncLifetime
{
    // SQLITE_CONSTRAINT_CHECK.
    private const int CheckFailed = 275;

    private const string OutboxInsert = """
        INSERT INTO "main"."billing""outbox"
          (message_id, route_key, message_name, schema_version, payload, attempts)
        VALUES (@message_id, 'route', 'name', 1, '{}', 0)
        """;

    // One valid row of each table. Its parameters are the table's identifiers.
    private static readonly string[] Inserts =
    [
        OutboxInsert,
        """
        INSERT INTO "main"."billing_inbox"
          (subscription_key, producer_key, message_id, receipt_id, message_name, schema_version, payload)
        VALUES ('billing', 'orders', @message_id, @receipt_id, 'name', 1, '{}')
        """,
        """
        INSERT INTO "main"."due""intents"
          (scope_key, schedule_id, occurrence_id, due_at, state, message_id, route_key, message_name,
           schema_version, payload)
        VALUES ('billing', @schedule_id, @occurrence_id, 0, 1, @message_id, 'route', 'name', 1, '{}')
        """,
        """
        INSERT INTO "main"."contribution""sets"
          (scope_key, work_id, generation_id, expected, completion, state)
        VALUES ('billing', @work_id, @generation_id, '[]', '{}', 1)
        """,
        """
        INSERT INTO "main"."set""contributions"
          (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
        VALUES ('billing', @work_id, @generation_id, 'warehouse', 'name', 1, '{}')
        """,
        """
        INSERT INTO "main"."recurring""intents"
          (scope_key, schedule_id, generation_id, definition, progress, state)
        VALUES ('billing', @schedule_id, @generation_id, '{}', '{}', 1)
        """,
        """
        INSERT INTO "main"."workflows"
          (workflow_type, id, definition_version, version, status, continuation_name,
           pending_command_id, initial_input, state, operations)
        VALUES ('workspace', @id, 1, 1, 1, 'created', @pending_command_id, '{}', '{}', '{"Protocol":1,"Operations":[]}')
        """,
    ];

    private readonly string _connection = SqliteBilling.NewDatabase();
    private readonly SqliteConnection _session = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    public static TheoryData<string, string> Identifiers
    {
        get
        {
            var identifiers = new TheoryData<string, string>();
            foreach (string insert in Inserts)
            foreach (Match parameter in Parameter().Matches(insert))
                identifiers.Add(insert, parameter.Groups["name"].Value);

            return identifiers;
        }
    }

    public async ValueTask InitializeAsync()
    {
        _session.ConnectionString = _connection;
        await _session.OpenAsync(Token);
        await ExecuteAsync(
            $"""
            {SqliteBilling.Ddl}
            {SqliteScheduling.Ddl}
            {SqliteMessagingSchema.CreateWorkflowTableSql(new("main", "workflows"))}
            """
        );
        // As in the sqlite3 shell, so that no foreign key refuses a contribution's identifier.
        await ExecuteAsync("PRAGMA foreign_keys = OFF");
    }

    public async ValueTask DisposeAsync()
    {
        await _session.DisposeAsync();
        SqliteBilling.DeleteDatabase(_connection);
    }

    // Microsoft.Data.Sqlite writes a Guid parameter in upper case, so another writer needs no
    // mistake to store this row. A dispatcher that published it could not settle it, and published
    // it again when the lease expired.
    [Fact]
    public async Task OutboxRow_InsertedWithAGuidParameter_IsRefusedByTheTableAndNeverPublishedTwice()
    {
        var refusal = await Record.ExceptionAsync(() =>
            ExecuteAsync(OutboxInsert, ("message_id", Guid.NewGuid()))
        );

        var publisher = new RecordingPublisher();
        var dispatcher = new SqliteOutboxDispatcher<StoredIdentifierTests>(
            SqliteBilling.Outbox,
            publisher,
            new() { LeaseDuration = TimeSpan.FromSeconds(30), RetryDelay = TimeSpan.Zero }
        );
        for (int turn = 0; turn < 2; turn++)
        {
            await dispatcher.DispatchAsync(_session, 1, Token);
            await ExecuteAsync(
                """UPDATE "main"."billing""outbox" SET lease_until = 0 WHERE lease_until IS NOT NULL"""
            );
        }

        Assert.InRange(publisher.Messages.Count, 0, 1);
        Assert.Equal(CheckFailed, Assert.IsType<SqliteException>(refusal).SqliteExtendedErrorCode);
    }

    // The last insert differs from the refused ones only in the form, so nothing else refused them.
    [Theory]
    [MemberData(nameof(Identifiers))]
    public async Task Identifier_InAnyFormButTheStoresOwn_IsRefusedByTheTable(
        string insert,
        string identifier
    )
    {
        const string Own = "0af76519-16cd-43dd-8448-eb211c80319c";
        string[] others =
        [
            Own.ToUpperInvariant(),
            Own.Replace("-", "", StringComparison.Ordinal),
            $"{{{Own}}}",
            $"({Own})",
            $" {Own}",
            $"{Own}\n",
            // As long as an identifier, with its hyphens and one character wrong.
            Own.Replace('f', '-'),
            Own.Replace('f', 'g'),
        ];
        foreach (string other in others)
        {
            var refusal = await Assert.ThrowsAsync<SqliteException>(() => InsertAsync(other));
            Assert.Equal(CheckFailed, refusal.SqliteExtendedErrorCode);
        }

        await InsertAsync(Own);

        Task InsertAsync(string value) =>
            ExecuteAsync(
                insert,
                [
                    .. Parameter()
                        .Matches(insert)
                        .Select(match => match.Groups["name"].Value)
                        .Select(name =>
                            (name, (object)(name == identifier ? value : Guid.NewGuid().ToString()))
                        ),
                ]
            );
    }

    private async Task ExecuteAsync(string sql, params (string Name, object Value)[] parameters)
    {
        await using var command = _session.CreateCommand();
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value);
        await command.ExecuteNonQueryAsync(Token);
    }

    [GeneratedRegex(@"@(?<name>[a-z_]+)")]
    private static partial Regex Parameter();
}
