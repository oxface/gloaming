using Gloaming.EventSourcing.EntityFrameworkCore;
using Gloaming.EventSourcing.EventStoreBehaviour.Storage;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.Sqlite.Tests;

// The cases here build a model and open no connection, so one database proves them.
public sealed class SqliteKeyConfigurationTests(SqliteFixture sqlite)
    : KeyConfigurationBehaviour(new SqliteDatabase(sqlite))
{
    // A row type is configured one way per model. The refused call changes nothing, so the model
    // keeps the first call's tables, check constraints and payload budget.
    [Theory]
    [InlineData("streams table")]
    [InlineData("events table")]
    [InlineData("schema")]
    [InlineData("payload budget")]
    [InlineData("plain keys")]
    [InlineData("header key")]
    [InlineData("event keys")]
    public void SecondCall_WithOtherOptionsOrKeys_IsRefusedAndChangesNothing(string other)
    {
        var options = new EventSourcingStorageOptions { MaxPayloadBytes = 5000 };
        Action<ModelBuilder> second = other switch
        {
            "streams table" => model =>
                Owned(model, options with { StreamsTable = "other_streams" }),
            "events table" => model => Owned(model, options with { EventsTable = "other_events" }),
            "schema" => model => Owned(model, options with { Schema = "other" }),
            "payload budget" => model => Owned(model, options with { MaxPayloadBytes = 6000 }),
            "plain keys" => model => Plain(model, options),
            "header key" => model =>
                model.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(
                    row => new { row.StreamType, row.Id },
                    row => new { row.Partition, row.EventId },
                    row => new { row.Partition, row.StreamId },
                    options
                ),
            "event keys" => model =>
                model.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(
                    row => new { row.Owner, row.Id },
                    row => new { row.EventName, row.EventId },
                    row => new { row.EventName, row.StreamId },
                    options
                ),
            _ => throw new ArgumentOutOfRangeException(nameof(other)),
        };
        void First(ModelBuilder model) => Owned(model, options);

        var refused = Build(model =>
        {
            First(model);
            Assert.Throws<InvalidOperationException>(() => second(model));
        });

        Assert.Equal(Describe(Build(First)), Describe(refused));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Model_AfterAnEqualSecondCall_IsThatOfOneCall(bool tenantKeys)
    {
        Action<ModelBuilder> call = tenantKeys
            ? model => Owned(model, new())
            : model => Plain(model, new() { MaxPayloadBytes = 5000 });

        var (twice, alone) = TwiceAndFirstAlone(call, call);

        Assert.Equal(Describe(alone), Describe(twice));
    }

    // Equal means the options and key names given, however the call spells them.
    [Fact]
    public void Model_AfterAnEqualSecondCallThroughTheKeyOverload_IsThatOfOneCall()
    {
        var (twice, alone) = TwiceAndFirstAlone(
            model => model.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(),
            model =>
                model.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(
                    row => row.Id,
                    row => row.EventId,
                    row => row.StreamId,
                    new()
                )
        );

        Assert.Equal(Describe(alone), Describe(twice));
    }

    [Fact]
    public void StreamRowType_SharedByASecondEventRowType_IsNotRefused()
    {
        var model = Build(model =>
        {
            Plain(model, new());
            model.ConfigureEventSourcingStorage<OwnedStreamRow, OrderEventRow>(
                new() { EventsTable = "order_events" }
            );
        });

        Assert.Equal(
            [
                "ck_event_streams_version",
                "ck_events_schema_version",
                "ck_events_stream_version",
                "ck_order_events_schema_version",
                "ck_order_events_stream_version",
            ],
            CheckNames(model)
        );
    }

    [Fact]
    public void StreamRowType_GivenAnotherTableByASecondEventRowType_IsRefused() =>
        Assert.Throws<InvalidOperationException>(() =>
            Build(model =>
            {
                Plain(model, new());
                model.ConfigureEventSourcingStorage<OwnedStreamRow, OrderEventRow>(
                    new() { StreamsTable = "other_streams", EventsTable = "order_events" }
                );
            })
        );

    private static void Plain(ModelBuilder model, EventSourcingStorageOptions options) =>
        model.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(options);

    private static void Owned(ModelBuilder model, EventSourcingStorageOptions options) =>
        model.ConfigureEventSourcingStorage<OwnedStreamRow, OwnedEventRow>(
            row => new { row.Owner, row.Id },
            row => new { row.Partition, row.EventId },
            row => new { row.Partition, row.StreamId },
            options
        );

    private (IModel Twice, IModel Alone) TwiceAndFirstAlone(
        Action<ModelBuilder> first,
        Action<ModelBuilder> second
    ) =>
        (
            Build(model =>
            {
                first(model);
                second(model);
            }),
            Build(first)
        );

    private IModel Build(Action<ModelBuilder> configure)
    {
        using var database = Context(Provider.UnreachableConnection, configure);
        return database.GetService<IDesignTimeModel>().Model;
    }

    private static IEnumerable<string> CheckNames(IModel model) =>
        model
            .GetEntityTypes()
            .SelectMany(type => type.GetCheckConstraints())
            .Select(check => check.ModelName)
            .Order(StringComparer.Ordinal);

    // EF's description of the model names no check constraint, so they are listed after it.
    private static string Describe(IModel model) =>
        model.ToDebugString(MetadataDebugStringOptions.LongDefault)
        + string.Concat(
            model
                .GetEntityTypes()
                .SelectMany(type => type.GetCheckConstraints())
                .Select(check => $"\n{check.EntityType.Name} {check.ModelName}: {check.Sql}")
        );
}
