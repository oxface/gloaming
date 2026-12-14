using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Seam.Contracts;

namespace Seam.EntityFrameworkCore;

// The whole EF adapter for outbox and inbox. It names no database package and calls none: the
// consumer passes the context's native connection and transaction to the database package it chose.
public static class EfStorage
{
    /// <summary>The native transaction under the context's explicit EF transaction.</summary>
    /// <remarks>The caller begins it through EF, so EF interceptors (RLS settings) have run.</remarks>
    public static DbTransaction NativeTransaction(this DbContext database) =>
        database.Database.CurrentTransaction?.GetDbTransaction()
        ?? throw new InvalidOperationException("Begin an explicit EF transaction first.");

    public static DbConnection NativeConnection(this DbContext database) =>
        database.Database.GetDbConnection();
}

/// <summary>An inbox handler whose local effects are tracked EF changes on the processing context.</summary>
/// <remarks>The caller begins the transaction through this context; no adoption (UseTransaction) is needed.</remarks>
public abstract class EfInboxHandler<TContext>(TContext database) : IInboxHandler<TContext>
    where TContext : DbContext
{
    protected TContext Database { get; } = database;

    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        if (!ReferenceEquals(Database.Database.CurrentTransaction?.GetDbTransaction(), delivery.Transaction))
            throw new InvalidOperationException("Process inside this context's transaction.");
        await HandleAsync(delivery.Message, cancellationToken);
        await Database.SaveChangesAsync(cancellationToken);
    }

    protected abstract Task HandleAsync(Gloaming.Messaging.IncomingMessage message, CancellationToken cancellationToken);
}
