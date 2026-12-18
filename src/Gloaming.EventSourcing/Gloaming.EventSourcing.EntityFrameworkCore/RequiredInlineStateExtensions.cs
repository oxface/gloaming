using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Gloaming.EntityFrameworkCore;
using Gloaming.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Explicit model declaration and native save-boundary validation; no saving or transaction wrapper.</summary>
public static class RequiredInlineStateExtensions
{
    internal const string Capability = "event-streams";

    // Each registration is three named string annotations on its inline-state entity type. They
    // stay in the design-time model, and so in migration snapshots: EF Core refuses runtime
    // annotations while OnModelCreating builds the model.
    private const string FamilyAnnotation = "Gloaming:RequiredInlineStateFamily";
    private const string StreamAnnotation = "Gloaming:RequiredInlineStateStream";
    private const string EventsAnnotation = "Gloaming:RequiredInlineStateEvents";

    private static readonly ConditionalWeakTable<IModel, Family[]> ResolvedFamilies = [];

    /// <summary>Declares the required stream/event/inline-state save association for one stable stream discriminator.</summary>
    public static ModelBuilder ConfigureRequiredInlineState<TStream, TStoredEvent, TState>(
        this ModelBuilder model,
        string streamType
    )
        where TStream : class, IEventStreamRecord
        where TStoredEvent : class, IStoredEventRecord
        where TState : class, IInlineStateRecord
    {
        ArgumentNullException.ThrowIfNull(model);
        ArgumentException.ThrowIfNullOrWhiteSpace(streamType);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(streamType.Length, 100);
        var stream = model.Model.FindEntityType(typeof(TStream))
            ?? throw new InvalidOperationException("Map the stream first.");
        var events = model.Model.FindEntityType(typeof(TStoredEvent))
            ?? throw new InvalidOperationException("Map the event envelope first.");
        var state = model.Model.FindEntityType(typeof(TState))
            ?? throw new InvalidOperationException("Map the inline row first.");
        _ = InlineStateMetadata.StreamForeignKey(model.Model, typeof(TStream), typeof(TState));
        if (
            events
                .GetForeignKeys()
                .SingleOrDefault(key => key.PrincipalKey == stream.FindPrimaryKey())
            is null
        )
            throw new InvalidOperationException(
                "Events must reference the complete stream primary key."
            );
        if (
            stream.FindProperty(nameof(IEventStreamRecord.Version))
                is not { IsConcurrencyToken: true, ValueGenerated: ValueGenerated.Never }
            || stream.FindProperty(nameof(IEventStreamRecord.ConcurrencyStamp))
                is not { IsConcurrencyToken: true, ValueGenerated: ValueGenerated.Never }
        )
            throw new InvalidOperationException("Use the native stream version concurrency token.");

        RequiredInlineStateRegistration[] registrations = Registrations(model.Model);
        if (registrations.Any(item => item.State == state.Name))
            throw new InvalidOperationException(
                "Use a distinct inline row type per registered aggregate family."
            );
        if (registrations.Any(item => item.Stream == stream.Name && item.Family == streamType))
            throw new InvalidOperationException(
                "This required inline state is already registered."
            );

        state.SetAnnotation(FamilyAnnotation, streamType);
        state.SetAnnotation(StreamAnnotation, stream.Name);
        state.SetAnnotation(EventsAnnotation, events.Name);
        model.RequireGloamingCapability(
            Capability,
            nameof(EventStreamCapabilityRegistration.AddEventStreamValidation)
        );
        return model;
    }

    internal static bool IsRegistered(
        IModel model,
        Type stream,
        Type events,
        Type state,
        string family
    ) =>
        Find(model, stream, family) is { } registration
        && registration.Events == model.FindEntityType(events)?.Name
        && registration.State == model.FindEntityType(state)?.Name;

    internal static bool HasRegistration(IModel model, Type stream, string family) =>
        Find(model, stream, family) is not null;

    internal static bool IsStateRegistered(IModel model, Type stream, Type state, string family) =>
        Find(model, stream, family) is { } registration
        && registration.State == model.FindEntityType(state)?.Name;

    private static RequiredInlineStateRegistration? Find(IModel model, Type stream, string family)
    {
        string? name = model.FindEntityType(stream)?.Name;

        return Families(model)
            .SingleOrDefault(item =>
                item.Registration.Stream == name && item.Registration.Family == family
            )
            ?.Registration;
    }

    // A finalized model cannot change, so its registrations and their metadata are cached per
    // model. Concurrent first lookups may each resolve them; every caller gets the cached array.
    private static Family[] Families(IModel model) => ResolvedFamilies.GetValue(model, Resolve);

    private static Family[] Resolve(IModel model) =>
        Registrations(model)
            .Select(registration =>
            {
                var stream = model.FindEntityType(registration.Stream)!;
                var events = model.FindEntityType(registration.Events)!;
                var state = model.FindEntityType(registration.State)!;
                var streamKey = stream.FindPrimaryKey()!;
                return new Family(
                    registration,
                    stream,
                    events,
                    state,
                    streamKey,
                    events.GetForeignKeys().Single(key => key.PrincipalKey == streamKey),
                    state.GetForeignKeys().Single(key => key.PrincipalKey == streamKey)
                );
            })
            .ToArray();

    private static RequiredInlineStateRegistration[] Registrations(IReadOnlyModel model) =>
        model
            .GetEntityTypes()
            .Where(state => state.FindAnnotation(FamilyAnnotation) is not null)
            .Select(state => new RequiredInlineStateRegistration(
                (string)state[FamilyAnnotation]!,
                (string)state[StreamAnnotation]!,
                (string)state[EventsAnnotation]!,
                state.Name
            ))
            .ToArray();

    // The registered capability's guard; it reads no database. With automatic detection on, the
    // save coordinator has already detected changes and suspended detection, and with it off
    // nothing detects, so Entries() doesn't scan again either way.
    // Inserted rows of a registered envelope type need a payload that AppendAsync would admit; an
    // inadmissible one throws JsonException.
    internal static void ValidateEventStreamChanges(this DbContext database)
    {
        EntityEntry[] entries = database.ChangeTracker.Entries().ToArray();
        if (RebuildSave.Validate(database, entries))
            return;

        ValidateAppends(database, entries);
    }

    internal static Task ValidateEventStreamChangesAsync(
        DbContext database,
        CancellationToken cancellationToken
    )
    {
        cancellationToken.ThrowIfCancellationRequested();
        database.ValidateEventStreamChanges();
        return Task.CompletedTask;
    }

    private static void ValidateAppends(DbContext database, EntityEntry[] entries)
    {
        HashSet<IEntityType> admittedEnvelopes = [];
        foreach (var registered in Families(database.Model))
        {
            string family = registered.Registration.Family;
            var streamModel = registered.Stream;
            var eventModel = registered.Events;
            var stateModel = registered.State;
            var streamKey = registered.StreamKey;
            var eventReference = registered.EventReference;
            var stateReference = registered.StateReference;
            var headers = entries.Where(entry => entry.Metadata == streamModel).ToArray();
            var events = entries
                .Where(entry =>
                    entry.Metadata == eventModel && entry.State != EntityState.Unchanged
                )
                .ToArray();
            var states = entries
                .Where(entry =>
                    entry.Metadata == stateModel && entry.State != EntityState.Unchanged
                )
                .ToArray();
            ValidateInsertedEvents(headers, events, streamKey, eventReference);
            // Families sharing one envelope type see the same inserted rows; admit them once.
            if (admittedEnvelopes.Add(eventModel))
                AdmitInsertedPayloads(events);
            foreach (var header in headers)
                ValidateAdvancingStream(
                    database,
                    header,
                    events,
                    states,
                    streamKey,
                    eventReference,
                    stateReference,
                    family
                );
            ValidateStateWrites(headers, states, streamKey, stateReference, family);
        }
    }

    private static void ValidateInsertedEvents(
        EntityEntry[] headers,
        EntityEntry[] events,
        IKey streamKey,
        IForeignKey eventReference
    )
    {
        foreach (var fact in events)
        {
            if (fact.State != EntityState.Added)
                Fail("Configured event envelopes are append-only.");
            var key = InlineStateMetadata.Values(fact, eventReference.Properties);
            var header = headers.SingleOrDefault(entry =>
                key.SequenceEqual(InlineStateMetadata.Values(entry, streamKey.Properties))
            );
            if (header is null || header.State is not (EntityState.Added or EntityState.Modified))
                Fail("An inserted event requires its tracked advancing stream header.");
        }
    }

    // AppendAsync admits the payloads it encodes, but a row staged directly through EF, or a
    // payload replaced after the append, reaches this save without that admission.
    private static void AdmitInsertedPayloads(EntityEntry[] events)
    {
        foreach (var fact in events)
        {
            var payload = ((IStoredEventRecord)fact.Entity).Payload;
            if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
                Fail("An inserted event requires a nonnull JSON payload.");

            JsonAdmission.AdmitSize(
                payload,
                "event payload",
                EventSourcingStorageExtensions.PayloadBudget(fact.Metadata)
            );
            _ = JsonAdmission.Admit(payload, "event payload");
        }
    }

    private static void ValidateAdvancingStream(
        DbContext database,
        EntityEntry header,
        EntityEntry[] events,
        EntityEntry[] states,
        IKey streamKey,
        IForeignKey eventReference,
        IForeignKey stateReference,
        string family
    )
    {
        var stream = (IEventStreamRecord)header.Entity;
        string? originalFamily =
            header.State == EntityState.Added
                ? null
                : (string?)header.Property(nameof(IEventStreamRecord.StreamType)).OriginalValue;
        if (stream.StreamType != family && originalFamily != family)
            return;
        if (header.State == EntityState.Unchanged)
            return;
        if (
            stream.StreamType != family
            || header.State is not (EntityState.Added or EntityState.Modified)
        )
            Fail("Registered aggregate streams cannot change family or be deleted.");
        if (database.Database.CurrentTransaction is null)
            Fail("Registered aggregate writes require an explicit native transaction.");
        if (
            stream.ConcurrencyStamp == Guid.Empty
            || (
                header.State == EntityState.Modified
                && (
                    !header.Property(nameof(IEventStreamRecord.ConcurrencyStamp)).IsModified
                    || Equals(
                        header.Property(nameof(IEventStreamRecord.ConcurrencyStamp)).OriginalValue,
                        stream.ConcurrencyStamp
                    )
                )
            )
        )
            Fail("Every append must advance the native header concurrency stamp.");
        long previous =
            header.State == EntityState.Added
                ? 0
                : (long)header.Property(nameof(IEventStreamRecord.Version)).OriginalValue!;
        if (
            previous < 0
            || (header.State == EntityState.Modified && previous == 0)
            || stream.Version <= previous
            || !EventStreamValidation.HasUtcTimeline(stream)
        )
            Fail("The registered stream must advance with valid UTC metadata.");
        if (
            header.State == EntityState.Modified
            && (
                !header.Property(nameof(IEventStreamRecord.Version)).IsModified
                || !InlineStateMetadata
                    .Values(header, streamKey.Properties, true)
                    .SequenceEqual(InlineStateMetadata.Values(header, streamKey.Properties))
                || !stream.CreatedAt.EqualsExact(
                    (DateTimeOffset)
                        header.Property(nameof(IEventStreamRecord.CreatedAt)).OriginalValue!
                )
            )
        )
            Fail("Preserve the stream key, creation time and original version token.");
        object?[] key = InlineStateMetadata.Values(header, streamKey.Properties);
        ValidateRequiredState(header, stream, previous, key, states, stateReference);
        ValidateEventRange(header, stream, previous, key, events, eventReference);
    }

    private static void ValidateRequiredState(
        EntityEntry header,
        IEventStreamRecord stream,
        long previous,
        object?[] key,
        EntityEntry[] states,
        IForeignKey stateReference
    )
    {
        var state = states.SingleOrDefault(entry =>
            key.SequenceEqual(InlineStateMetadata.Values(entry, stateReference.Properties))
        );
        if (state is null || state.State != header.State)
            Fail("Every registered append requires matching changed aggregate state.");
        var row = (IInlineStateRecord)state!.Entity;
        if (row.Version != stream.Version || !row.RecordedAt.EqualsExact(stream.UpdatedAt))
            Fail("Aggregate state must represent the advanced stream version and recorded time.");
        if (
            state.State == EntityState.Modified
            && (
                (long)state.Property(nameof(IInlineStateRecord.Version)).OriginalValue! != previous
                || !state.Property(nameof(IInlineStateRecord.Version)).IsModified
                || !InlineStateMetadata
                    .Values(state, stateReference.Properties, true)
                    .SequenceEqual(key)
            )
        )
            Fail("Preserve the observed inline key/version token.");
    }

    private static void ValidateEventRange(
        EntityEntry header,
        IEventStreamRecord stream,
        long previous,
        object?[] key,
        EntityEntry[] events,
        IForeignKey eventReference
    )
    {
        var batch = events
            .Where(entry =>
                key.SequenceEqual(InlineStateMetadata.Values(entry, eventReference.Properties))
            )
            .Select(entry => (IStoredEventRecord)entry.Entity)
            .OrderBy(row => row.StreamVersion)
            .ToArray();
        if (batch.LongLength != stream.Version - previous)
            Fail("The entire advanced event range must be included in this save.");
        DateTimeOffset time =
            previous == 0
                ? stream.CreatedAt
                : (DateTimeOffset)
                    header.Property(nameof(IEventStreamRecord.UpdatedAt)).OriginalValue!;
        for (int index = 0; index < batch.Length; index++)
        {
            var fact = batch[index];
            if (
                fact.StreamVersion != previous + index + 1
                || fact.RecordedAt.Offset != TimeSpan.Zero
                || fact.RecordedAt < time
                || fact.RecordedAt > stream.UpdatedAt
            )
                Fail("New event positions and UTC times must match the captured range.");
            time = fact.RecordedAt;
        }
        if (
            batch.Length == 0
            || !time.EqualsExact(stream.UpdatedAt)
            || (previous == 0 && !batch[0].RecordedAt.EqualsExact(stream.CreatedAt))
        )
            Fail("Event range endpoints must match stream timestamps.");
    }

    private static void ValidateStateWrites(
        EntityEntry[] headers,
        EntityEntry[] states,
        IKey streamKey,
        IForeignKey stateReference,
        string family
    )
    {
        foreach (var state in states)
        {
            var key = InlineStateMetadata.Values(state, stateReference.Properties);
            var header = headers.SingleOrDefault(entry =>
                key.SequenceEqual(InlineStateMetadata.Values(entry, streamKey.Properties))
            );
            if (
                header is null
                || header.State is not (EntityState.Added or EntityState.Modified)
                || ((IEventStreamRecord)header.Entity).StreamType != family
            )
                Fail("Aggregate state cannot change independently of its registered append.");
        }
    }

    [DoesNotReturn]
    private static void Fail(string message) => throw new InvalidOperationException(message);

    private sealed record Family(
        RequiredInlineStateRegistration Registration,
        IEntityType Stream,
        IEntityType Events,
        IEntityType State,
        IKey StreamKey,
        IForeignKey EventReference,
        IForeignKey StateReference
    );
}
