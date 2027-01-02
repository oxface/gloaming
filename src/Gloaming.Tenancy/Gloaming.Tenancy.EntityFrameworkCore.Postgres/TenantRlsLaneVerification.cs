using System.Data.Common;
using Gloaming.StorageVerification.StorageAuthoring;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// The checks of TenantRls.VerifyLaneAsync as one of the registered storage verifications, on the
// connection that the application passes to the one call.
internal sealed class TenantRlsLaneVerification(Type storeKey, string exemptRole)
    : IStorageVerification
{
    public string Name => $"tenant row security lane of {storeKey}";

    public Task<IReadOnlyList<string>> FindDifferencesAsync(
        DbConnection connection,
        CancellationToken cancellationToken
    )
    {
        ArgumentNullException.ThrowIfNull(connection);

        return TenantRls.CheckLaneSessionAsync(connection, exemptRole, cancellationToken);
    }
}
