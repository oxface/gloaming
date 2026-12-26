using System.Data.Common;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

internal sealed class RlsTransactionLifetime(
    DbTransaction native,
    Guid transactionId,
    IRelationalConnection owner,
    string setting,
    string tenant
)
{
    internal DbTransaction Native { get; } = native;
    internal Guid TransactionId { get; } = transactionId;
    internal IRelationalConnection Owner { get; } = owner;
    internal string Setting { get; } = setting;
    internal string Tenant { get; } = tenant;
}
