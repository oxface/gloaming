using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using static Gloaming.EventSourcing.EventStoreBehaviour.RebuildConsumer;

namespace Gloaming.EventSourcing.Postgres.Tests;

// The shared proofs, plus what the name that Npgsql reports decides: a new stream, and each way in
// which the database can have another name than the model. An unknown name stays a lost race.
public sealed class PostgresOwnUniqueIndexTests(PostgreSqlFixture postgres)
    : OwnUniqueIndexBehaviour(new PostgreSqlDatabase(postgres))
{
    [Theory]
    [InlineData(Mapping.StateIndex)]
    [InlineData(Mapping.HeaderIndex)]
    [InlineData(Mapping.Renamed)]
    public async Task OwnIndex_ViolatedByANewStream_IsNotAStreamConflictOnPostgres(Mapping mapping)
    {
        string connection = await CreateAsync(mapping);

        var failure = await ViolateByCreationAsync(mapping, connection);

        AssertViolates(failure, "one_active");
        Assert.False(IsStreamConflict(failure), Chain(failure));
        Assert.False(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }

    [Fact]
    public async Task OwnIndex_ViolatedByAnAppendWithoutAClassifier_IsNotAStreamConflictOnPostgres()
    {
        string connection = await CreateAsync(Mapping.StateIndex);

        var failure = await ViolateByAppendAsync(Mapping.StateIndex, connection);

        AssertViolates(failure, "one_active");
        Assert.False(EventStreamConflicts.IsStreamConflict(failure), Chain(failure));
    }

    // The cut names are unknown to the model, and the shared one is a stream's key as well.
    [Theory]
    [InlineData(Mapping.WiderKeys, Race.Creation)]
    [InlineData(Mapping.WiderKeys, Race.Position)]
    [InlineData(Mapping.WiderKeys, Race.MissingState)]
    [InlineData(Mapping.LongNames, Race.Creation)]
    [InlineData(Mapping.LongNames, Race.Position)]
    [InlineData(Mapping.LongNames, Race.MissingState)]
    [InlineData(Mapping.SharedName, Race.Creation)]
    public async Task LostRace_UnderANameThatCanMislead_IsAStreamConflictOnPostgres(
        Mapping mapping,
        Race race
    )
    {
        string connection = await CreateAsync(mapping);

        var failure = await LoseAsync(mapping, connection, race);

        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // PostgreSQL checks the indexes of a table in the order in which they were created, so after
    // the stream's own constraint was made again it reports the application's wider one.
    [Theory]
    [InlineData(Race.Creation, "wider_header")]
    [InlineData(Race.Position, "wider_position")]
    [InlineData(Race.MissingState, "wider_state")]
    public async Task LostRace_ReportedAsAWiderConstraint_IsAStreamConflictOnPostgres(
        Race race,
        string constraint
    )
    {
        string connection = await CreateAsync(Mapping.WiderKeys);
        await ExecuteAsync(
            Provider,
            connection,
            """
            ALTER TABLE ledger.event_streams DROP CONSTRAINT "PK_event_streams" CASCADE;
            ALTER TABLE ledger.event_streams ADD CONSTRAINT "PK_event_streams" PRIMARY KEY (id);
            ALTER TABLE ledger.balances DROP CONSTRAINT "PK_balances";
            ALTER TABLE ledger.balances ADD CONSTRAINT "PK_balances" PRIMARY KEY ("LedgerId");
            DROP INDEX ledger."IX_events_stream_id_stream_version";
            CREATE UNIQUE INDEX "IX_events_stream_id_stream_version"
                ON ledger.events (stream_id, stream_version);
            """
        );

        var failure = await LoseAsync(Mapping.WiderKeys, connection, race);

        AssertViolates(failure, constraint);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    [Theory]
    [InlineData(Race.Creation, "header_key")]
    [InlineData(Race.Position, "position")]
    [InlineData(Race.MissingState, "state_key")]
    public async Task LostRace_UnderANameThatTheModelLacks_IsAStreamConflictOnPostgres(
        Race race,
        string constraint
    )
    {
        string connection = await CreateAsync(Mapping.StateIndex);
        await ExecuteAsync(
            Provider,
            connection,
            """
            ALTER INDEX ledger."PK_event_streams" RENAME TO header_key;
            ALTER INDEX ledger."IX_events_stream_id_stream_version" RENAME TO position;
            ALTER INDEX ledger."PK_balances" RENAME TO state_key;
            """
        );

        var failure = await LoseAsync(Mapping.StateIndex, connection, race);

        AssertViolates(failure, constraint);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // PostgreSQL reports the index of the partition, which no model has.
    [Theory]
    [InlineData(Race.Creation, "event_streams_0_pkey")]
    [InlineData(Race.Position, "events_0_stream_id_stream_version_idx")]
    [InlineData(Race.MissingState, "balances_0_pkey")]
    public async Task LostRace_OnPartitionedTables_IsAStreamConflictOnPostgres(
        Race race,
        string constraint
    )
    {
        string connection = await CreateAsync(Mapping.HeaderIndex);
        await ExecuteAsync(
            Provider,
            connection,
            Partition("events", "HASH (stream_id)", "WITH (MODULUS 1, REMAINDER 0)"),
            Partition("balances", "HASH (\"LedgerId\")", "WITH (MODULUS 1, REMAINDER 0)"),
            Partition("event_streams", "HASH (id)", "WITH (MODULUS 1, REMAINDER 0)"),
            """
            ALTER TABLE ledger.event_streams ADD CONSTRAINT "PK_event_streams" PRIMARY KEY (id);
            ALTER TABLE ledger.balances ADD CONSTRAINT "PK_balances" PRIMARY KEY ("LedgerId");
            CREATE UNIQUE INDEX "IX_events_stream_id_stream_version"
                ON ledger.events (stream_id, stream_version);
            """
        );

        var failure = await LoseAsync(Mapping.HeaderIndex, connection, race);

        AssertViolates(failure, constraint);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // The limit, not the wish: where the database reports a name that the model lacks, or that is a
    // stream's key too, the application's own rule is still taken for a lost race.
    [Theory]
    [InlineData(Mapping.StateIndex, "renamed")]
    [InlineData(Mapping.StateIndex, "balances_0_RecordedAt_idx")]
    [InlineData(
        Mapping.LongNames,
        "iiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiiii"
    )]
    [InlineData(Mapping.SharedName, "one_active")]
    public async Task OwnIndex_UnderANameThatDoesNotIdentifyIt_IsTakenForAStreamConflictOnPostgres(
        Mapping mapping,
        string constraint
    )
    {
        string connection = await CreateAsync(mapping);
        if (constraint == "renamed")
            await ExecuteAsync(
                Provider,
                connection,
                "ALTER INDEX ledger.one_active RENAME TO renamed"
            );
        else if (constraint.StartsWith("balances_0", StringComparison.Ordinal))
            await ExecuteAsync(
                Provider,
                connection,
                Partition("balances", "RANGE (\"RecordedAt\")", "FROM (MINVALUE) TO (MAXVALUE)"),
                """
                CREATE UNIQUE INDEX one_active ON ledger.balances ("RecordedAt")
                    WHERE "Version" >= 2
                """
            );

        var failure = await ViolateByAppendAsync(mapping, connection);

        AssertViolates(failure, constraint);
        Assert.True(IsStreamConflict(failure), Chain(failure));
    }

    // Replaces an empty table by a partitioned one without constraints, with one partition.
    private static string Partition(string table, string key, string bounds) => $"""
        ALTER TABLE ledger.{table} RENAME TO replaced;
        CREATE TABLE ledger.{table} (LIKE ledger.replaced) PARTITION BY {key};
        DROP TABLE ledger.replaced CASCADE;
        CREATE TABLE ledger.{table}_0 PARTITION OF ledger.{table} FOR VALUES {bounds};
        """;

    private static void AssertViolates(DbUpdateException failure, string constraint) =>
        Assert.Equal(
            constraint,
            Assert.IsType<PostgresException>(failure.InnerException).ConstraintName
        );
}
