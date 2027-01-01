using System.Data.Common;
using Gloaming.StorageVerification.StorageAuthoring;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.StorageVerification;

/// <summary>Verifies, in one call, the storage that an application registered with the registration
/// methods of Gloaming's storage packages.</summary>
/// <remarks>
/// <para>
/// Each registration method that takes a table records it under its store key, and the registration
/// of tenant row security records its policies under the type of its context. A tenantless lane is
/// recorded under a store key of its own, because its login is another one. Nothing calls these
/// methods for the application: it chooses when.
/// </para>
/// <para>
/// A store that the application constructs itself is not recorded, and its table is absent from the
/// returned names. Use the storage package's own <c>Verify…TableAsync</c> method for it.
/// </para>
/// </remarks>
public static class StorageVerificationServiceProviderExtensions
{
    /// <summary>Verifies the storage registered under every store key.</summary>
    /// <remarks>Everything registered must be in the database of the one connection. When modules
    /// have databases or logins of their own, call
    /// <see cref="VerifyGloamingStorageAsync{TStore}"/> once for each.</remarks>
    /// <param name="services">The application's service provider.</param>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text. It is one of the login that the module runs
    /// with, to the database and with the search path that the module uses. A pass says nothing
    /// about another database, and tenant row security verifies the login too.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>The name of everything that was verified, such as <c>outbox table sales.outbox</c>,
    /// each once and in ordinal order.</returns>
    /// <exception cref="InvalidOperationException">Something differs, and the message lists every
    /// difference and violation; or nothing is registered; or the service provider doesn't support
    /// keyed services; or a verification can't run, because the connection has a transaction, an
    /// ambient transaction is current, the connection is not open or is of a driver that a
    /// verification can't use, it lacks a right that the message names, the database has an older
    /// compatibility level than a verification needs, or the context that selects the tables for
    /// row security can't be created without a tenant or has a model that can't be
    /// verified.</exception>
    /// <exception cref="DbException">The database refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task<IReadOnlyList<string>> VerifyGloamingStorageAsync(
        this IServiceProvider services,
        DbConnection connection,
        CancellationToken cancellationToken = default
    ) => VerifyAsync(services, KeyedService.AnyKey, "", connection, cancellationToken);

    /// <summary>Verifies the storage registered under one store key.</summary>
    /// <typeparam name="TStore">The key that the registrations name.</typeparam>
    /// <param name="services">The application's service provider.</param>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text. It is one of the login that the module runs
    /// with, to the database and with the search path that the module uses. A pass says nothing
    /// about another database, and tenant row security verifies the login too.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>The name of everything that was verified, such as <c>outbox table sales.outbox</c>,
    /// each once and in ordinal order.</returns>
    /// <exception cref="InvalidOperationException">Something differs, and the message lists every
    /// difference and violation; or nothing is registered under <typeparamref name="TStore"/>; or
    /// the service provider doesn't support keyed services; or a verification can't run, because the
    /// connection has a transaction, an ambient transaction is current, the connection is not open
    /// or is of a driver that a verification can't use, it lacks a right that the message names, the
    /// database has an older compatibility level than a verification needs, or the context that
    /// selects the tables for row security can't be created without a tenant or has a model that
    /// can't be verified.</exception>
    /// <exception cref="DbException">The database refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static Task<IReadOnlyList<string>> VerifyGloamingStorageAsync<TStore>(
        this IServiceProvider services,
        DbConnection connection,
        CancellationToken cancellationToken = default
    ) =>
        VerifyAsync(
            services,
            typeof(TStore),
            $" under {typeof(TStore)}",
            connection,
            cancellationToken
        );

    private static async Task<IReadOnlyList<string>> VerifyAsync(
        IServiceProvider services,
        object storeKey,
        string place,
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(connection);

        // A name starts with the capability and then the table, so this order keeps the lines of one
        // table together, whatever the order of the registrations.
        IStorageVerification[] verifications =
        [
            .. services
                .GetKeyedServices<IStorageVerification>(storeKey)
                .OrderBy(verification => verification.Name, StringComparer.Ordinal),
        ];
        if (verifications.Length == 0)
            throw new InvalidOperationException(
                $"No Gloaming storage is registered{place}, so there is nothing to verify."
            );

        return await StorageVerifications.VerifyAsync(verifications, connection, cancellationToken);
    }
}
