using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Registers explicit native stream/event mappings without choosing consumer ownership, decoding or transactions.</summary>
public static class EventSourcingStorageModelBuilderExtensions
{
    // Policy: the column widths this mapping gives both names. The append checks them before
    // anything is tracked.
    internal const int MaxStreamTypeLength = 100;
    internal const int MaxEventNameLength = 200;

    private const string PayloadBudgetAnnotation = "Gloaming:EventPayloadBudget";

    // What each row type was first configured with, held while its model is built. EF refuses a
    // runtime annotation then, and an ordinary one would reach the consumer's migration snapshot.
    private static readonly ConditionalWeakTable<IMutableEntityType, object> Configured = new();

    /// <summary>Registers storage using Id/EventId keys and StreamId references, without tenancy.</summary>
    /// <remarks>A later call for the same row types must give equal options and the same keys.</remarks>
    /// <exception cref="InvalidOperationException">
    /// An earlier call configured a row type with other options or keys.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="EventSourcingStorageOptions.MaxPayloadBytes"/> is not positive.
    /// </exception>
    public static ModelBuilder ConfigureEventSourcingStorage<TStreamRecord, TStoredEventRecord>(
        this ModelBuilder model,
        EventSourcingStorageOptions? options = null
    )
        where TStreamRecord : class, IEventStreamRecord
        where TStoredEventRecord : class, IStoredEventRecord =>
        model.ConfigureEventSourcingStorage<TStreamRecord, TStoredEventRecord>(
            row => row.Id,
            row => row.EventId,
            row => row.StreamId,
            options
        );

    /// <summary>
    /// Registers two consumer row types using native key expressions. Payload/provider mapping,
    /// ownership filters, migrations, value population and saving remain consumer responsibilities.
    /// </summary>
    /// <remarks>A later call for the same row types must give equal options and the same keys.</remarks>
    /// <exception cref="InvalidOperationException">
    /// An earlier call configured a row type with other options or keys.
    /// </exception>
    /// <exception cref="ArgumentOutOfRangeException">
    /// <see cref="EventSourcingStorageOptions.MaxPayloadBytes"/> is not positive.
    /// </exception>
    public static ModelBuilder ConfigureEventSourcingStorage<TStreamRecord, TStoredEventRecord>(
        this ModelBuilder model,
        Expression<Func<TStreamRecord, object?>> streamKey,
        Expression<Func<TStoredEventRecord, object?>> eventKey,
        Expression<Func<TStoredEventRecord, object?>> eventStreamKey,
        EventSourcingStorageOptions? options = null
    )
        where TStreamRecord : class, IEventStreamRecord
        where TStoredEventRecord : class, IStoredEventRecord
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentNullException.ThrowIfNull(streamKey);
        ArgumentNullException.ThrowIfNull(eventKey);
        ArgumentNullException.ThrowIfNull(eventStreamKey);
        options ??= new EventSourcingStorageOptions();
        ArgumentException.ThrowIfNullOrWhiteSpace(options.StreamsTable);
        ArgumentException.ThrowIfNullOrWhiteSpace(options.EventsTable);
        if (options.Schema is not null)
            ArgumentException.ThrowIfNullOrWhiteSpace(options.Schema);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(options.MaxPayloadBytes);
        if (
            options.StreamsTable == options.EventsTable
            || typeof(TStreamRecord) == typeof(TStoredEventRecord)
        )
            throw new ArgumentException(
                "Use distinct stream/event row types and tables.",
                nameof(options)
            );

        var stream = model.Entity<TStreamRecord>();
        var stored = model.Entity<TStoredEventRecord>();
        if (
            !StreamModel.IsOrdinaryEntity(stream.Metadata)
            || !StreamModel.IsOrdinaryEntity(stored.Metadata)
        )
            throw new InvalidOperationException("Use ordinary independent single-table row types.");

        // Checked before the call configures anything, although both row types are in the model by
        // now and the header is recorded even when the event row type is refused. What the call was
        // given is compared, not the model, which the consumer may go on configuring between calls.
        if (
            !IsAsFirstConfigured(
                stream.Metadata,
                new StreamRows(options.StreamsTable, options.Schema, Names(streamKey))
            )
            || !IsAsFirstConfigured(
                stored.Metadata,
                new EventRows(
                    typeof(TStreamRecord),
                    options,
                    Names(eventKey),
                    Names(eventStreamKey)
                )
            )
        )
            throw new InvalidOperationException(
                $"An earlier ConfigureEventSourcingStorage call configured {typeof(TStreamRecord).Name} or {typeof(TStoredEventRecord).Name} with other options, keys or row types. Give the final ones in one call."
            );

        stream.ToTable(options.StreamsTable, options.Schema, table =>
            table.HasCheckConstraint($"ck_{options.StreamsTable}_version", "version >= 1")
        );
        stream.Property(row => row.Id).HasColumnName("id").ValueGeneratedNever();
        stream
            .Property(row => row.StreamType)
            .HasColumnName("stream_type")
            .HasMaxLength(MaxStreamTypeLength);
        stream
            .Property(row => row.Version)
            .HasColumnName("version")
            .IsConcurrencyToken()
            .ValueGeneratedNever();
        stream
            .Property(row => row.ConcurrencyStamp)
            .HasColumnName("concurrency_stamp")
            .IsConcurrencyToken()
            .ValueGeneratedNever();
        stream.Property(row => row.CreatedAt).HasColumnName("created_at");
        stream.Property(row => row.UpdatedAt).HasColumnName("updated_at");

        stored.ToTable(options.EventsTable, options.Schema, table =>
        {
            table.HasCheckConstraint(
                $"ck_{options.EventsTable}_stream_version",
                "stream_version >= 1"
            );
            table.HasCheckConstraint(
                $"ck_{options.EventsTable}_schema_version",
                "schema_version >= 1"
            );
        });
        stored.Property(row => row.EventId).HasColumnName("event_id").ValueGeneratedNever();
        stored.Property(row => row.StreamId).HasColumnName("stream_id");
        stored.Property(row => row.StreamVersion).HasColumnName("stream_version");
        stored
            .Property(row => row.EventName)
            .HasColumnName("event_name")
            .HasMaxLength(MaxEventNameLength);
        stored.Property(row => row.SchemaVersion).HasColumnName("schema_version");
        stored.Property(row => row.RecordedAt).HasColumnName("recorded_at");
        stored.Property(row => row.Payload).HasColumnName("payload");
        // Only a budget other than the default is recorded, so a model that keeps the default,
        // and its migration snapshot, don't change.
        if (options.MaxPayloadBytes != JsonAdmission.DefaultMaxBytes)
            stored.HasAnnotation(PayloadBudgetAnnotation, options.MaxPayloadBytes);

        var headerKey = stream.HasKey(streamKey).Metadata;
        var envelopeKey = stored.HasKey(eventKey).Metadata;
        RequireIdentity(headerKey.Properties, nameof(IEventStreamRecord.Id));
        RequireIdentity(envelopeKey.Properties, nameof(IStoredEventRecord.EventId));
        var relationship = stored
            .HasOne<TStreamRecord>()
            .WithMany()
            .HasForeignKey(eventStreamKey)
            .OnDelete(DeleteBehavior.Restrict)
            .Metadata;
        RequireIdentity(relationship.Properties, nameof(IStoredEventRecord.StreamId));
        if (
            relationship.PrincipalKey != headerKey
            || envelopeKey.Properties.Count != relationship.Properties.Count
            || !envelopeKey
                .Properties.Take(envelopeKey.Properties.Count - 1)
                .SequenceEqual(relationship.Properties.Take(relationship.Properties.Count - 1))
        )
            throw new InvalidOperationException(
                "Stream references and event identities must use matching ownership prefixes and the stream primary key."
            );
        stored
            .HasIndex([
                .. relationship.Properties.Select(property => property.Name),
                nameof(IStoredEventRecord.StreamVersion),
            ])
            .IsUnique();
        return model;
    }

    // The events table's payload budget, recorded by ConfigureEventSourcingStorage.
    internal static int PayloadBudget(IReadOnlyEntityType? events) =>
        events?.FindAnnotation(PayloadBudgetAnnotation)?.Value as int?
        ?? JsonAdmission.DefaultMaxBytes;

    private static bool IsAsFirstConfigured(IMutableEntityType rows, object given) =>
        Configured.GetValue(rows, _ => given).Equals(given);

    private static string Names(LambdaExpression key) =>
        string.Join(',', key.GetMemberAccessList().Select(member => member.Name));

    private static void RequireIdentity(IReadOnlyList<IMutableProperty> properties, string last)
    {
        if (properties[^1].Name != last || !properties.All(StreamModel.IsUnconvertedMember))
            throw new InvalidOperationException(
                $"Use mapped, unconverted identity properties ending in {last}."
            );
    }

    // Only what shapes the header, because event row types with other options may share it. A new
    // option that shapes the header belongs here too.
    private sealed record StreamRows(string Table, string? Schema, string Key);

    // A record compares every option, a new one too.
    private sealed record EventRows(
        Type Stream,
        EventSourcingStorageOptions Options,
        string Key,
        string StreamKey
    );
}
