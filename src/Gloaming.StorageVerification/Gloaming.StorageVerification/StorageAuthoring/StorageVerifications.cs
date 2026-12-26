using System.Data.Common;

namespace Gloaming.StorageVerification.StorageAuthoring;

/// <summary>Runs storage verifications and reports their differences in one message.</summary>
public static class StorageVerifications
{
    /// <summary>Runs every verification in turn on one connection and throws when any finds a
    /// difference.</summary>
    /// <remarks>A name doesn't always identify one verification: <c>a.b</c> and <c>c</c> give the same
    /// one as <c>a</c> and <c>b.c</c>. So every verification runs, also one whose name came before, and
    /// only an equal name and an equal line are reported once.</remarks>
    /// <param name="verifications">What to verify.</param>
    /// <param name="connection">An open connection with no transaction on it, neither one begun
    /// through the driver nor one begun with SQL text.</param>
    /// <param name="cancellationToken">Cancels the comparison.</param>
    /// <returns>The name of each verification, in the given order; an equal name once.</returns>
    /// <exception cref="InvalidOperationException">Something differs, and the message lists every
    /// difference of every verification, one per line; or a verification can't run, because the
    /// connection has a transaction, an ambient transaction is current, the connection is not open
    /// or is of a driver that the verification can't use, or it lacks a right. That ends the call
    /// at once with that verification's own message.</exception>
    /// <exception cref="DbException">The database refused a statement.</exception>
    /// <exception cref="OperationCanceledException">The token was cancelled before the comparison
    /// completed.</exception>
    public static async Task<IReadOnlyList<string>> VerifyAsync(
        IEnumerable<IStorageVerification> verifications,
        DbConnection connection,
        CancellationToken cancellationToken = default
    )
    {
        ArgumentNullException.ThrowIfNull(verifications);
        ArgumentNullException.ThrowIfNull(connection);

        var names = new List<string>();
        var lines = new List<string>();
        foreach (var verification in verifications)
        {
            var differences = await verification.FindDifferencesAsync(
                connection,
                cancellationToken
            );
            if (!names.Contains(verification.Name))
                names.Add(verification.Name);

            lines.AddRange(
                differences
                    .Select(difference => $"\n- {verification.Name}: {difference}")
                    .Except(lines)
            );
        }

        if (lines.Count > 0)
            throw new InvalidOperationException(
                "Gloaming storage verification failed:" + string.Concat(lines)
            );

        return names;
    }
}
