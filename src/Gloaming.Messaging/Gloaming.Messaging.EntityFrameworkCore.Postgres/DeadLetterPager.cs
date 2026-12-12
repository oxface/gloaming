using System.Linq.Expressions;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Keyset pager shared by inbox and outbox dead letters. A continuation scope always binds the
// store, the record's mapped schema and table, the lane and the failure-code filter, so a
// position from another table, lane or filter rejects before database work. Stores keep their
// own lane filters, metadata projections and lifecycle commands.
internal sealed class DeadLetterPager<TRecord, TItem>
{
    private readonly DbContext database;
    private readonly string store;
    private readonly string schema;
    private readonly string table;
    private readonly Expression<Func<TRecord, DeadLetterKey<TRecord>>> keys;
    private readonly Expression<Func<TRecord, TItem>> metadata;
    private readonly Func<TItem, (DateTimeOffset DeadLetteredAt, Guid MessageId)> position;

    internal DeadLetterPager(
        DbContext database,
        string store,
        Expression<Func<TRecord, DeadLetterKey<TRecord>>> keys,
        Expression<Func<TRecord, TItem>> metadata,
        Func<TItem, (DateTimeOffset DeadLetteredAt, Guid MessageId)> position
    )
    {
        var entity = database.Model.FindEntityType(typeof(TRecord))
            ?? throw new InvalidOperationException("Map the provided dead-letter record.");

        this.database = database;
        this.store = store;
        schema = entity.GetSchema()
            ?? throw new InvalidOperationException("Map the dead-letter record's explicit schema.");
        table = entity.GetTableName()
            ?? throw new InvalidOperationException("Map the dead-letter record's explicit table.");
        this.keys = keys;
        this.metadata = metadata;
        this.position = position;
    }

    // Validates a store's public query before any storage work; argument errors name that query.
    internal Request Admit(
        IReadOnlyList<string> lane,
        (int PageSize, string? FailureCode, string? After) query
    )
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(query.PageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(query.PageSize, 100);
        if (query.FailureCode is { } code && !FailureAccounting.IsCode(code))
            throw new ArgumentException(
                $"Use a nonblank failure code of at most {FailureAccounting.MaximumCodeLength} characters.",
                nameof(query)
            );

        string?[] identity = [store, schema, table, .. lane, query.FailureCode];
        string scope = Convert.ToHexString(
            SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(identity))
        );
        var cursor = query.After is null ? null : DeadLetterCursor.Decode(query.After, scope);
        return new(scope, query.PageSize, query.FailureCode, cursor);
    }

    // Reads one page from the caller's lane-filtered rows in a short ReadCommitted transaction.
    internal async Task<(TItem[] Items, string? NextCursor)> ReadAsync(
        IQueryable<TRecord> deadLetters,
        Request request,
        CancellationToken cancellationToken
    )
    {
        await using var transaction = await database.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.ReadCommitted,
            cancellationToken
        );
        var rows = deadLetters.Select(keys);
        if (request.FailureCode is { } code)
            rows = rows.Where(row => row.FailureCode == code);
        if (request.After is { } cursor)
            rows = rows.Where(row =>
                EF.Functions.GreaterThan(
                    ValueTuple.Create(row.DeadLetteredAt, row.MessageId),
                    ValueTuple.Create(cursor.DeadLetteredAt, cursor.MessageId)
                )
            );

        var observed = await rows.OrderBy(row => row.DeadLetteredAt)
            .ThenBy(row => row.MessageId)
            .Select(row => row.Record)
            .Select(metadata)
            .Take(request.PageSize + 1)
            .ToArrayAsync(cancellationToken);
        var items = observed.Take(request.PageSize).ToArray();
        string? next = null;
        if (observed.Length > request.PageSize)
        {
            var (deadLetteredAt, messageId) = position(items[^1]);
            next = new DeadLetterCursor(1, request.Scope, deadLetteredAt, messageId).Encode();
        }

        await transaction.CommitAsync(cancellationToken);
        return (items, next);
    }

    internal sealed record Request(
        string Scope,
        int PageSize,
        string? FailureCode,
        DeadLetterCursor? After
    );
}

// Keyset columns of one dead-lettered record, projected for the shared ordering and filters.
internal sealed class DeadLetterKey<TRecord>
{
    internal required TRecord Record { get; init; }
    internal required DateTimeOffset DeadLetteredAt { get; init; }
    internal required Guid MessageId { get; init; }
    internal required string? FailureCode { get; init; }
}
