using System.Data.Common;

namespace Gloaming.StorageVerification.StorageAuthoring;

/// <summary>Compares one piece of storage that Gloaming provides, such as a table, with what this
/// version needs.</summary>
/// <remarks>Gloaming's storage packages implement this interface; it is not a supported extension
/// point. A registration method of such a package records one for each table that it takes, or for
/// what else it needs in the database, as a keyed singleton under the type of its store key, and
/// <see cref="StorageVerificationServiceProviderExtensions.VerifyGloamingStorageAsync{TStore}"/> reads
/// them back.</remarks>
public interface IStorageVerification
{
    /// <summary>What is verified, with its full name, such as
    /// <c>outbox table sales.outbox</c>.</summary>
    string Name { get; }

    /// <summary>Compares the live storage with what this version needs and changes
    /// nothing.</summary>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text. It is one of the login that the application
    /// runs with, to the database and with the search path that the application uses. A
    /// verification may verify that login too.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>Each difference as one line without <see cref="Name"/>; empty when nothing
    /// differs.</returns>
    /// <exception cref="InvalidOperationException">The comparison can't run: the connection has a
    /// transaction, an ambient transaction is current, the connection is not open or is of a driver
    /// that the verification can't use, or it lacks a right that the message names.</exception>
    /// <exception cref="DbException">The database refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    Task<IReadOnlyList<string>> FindDifferencesAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    );
}
