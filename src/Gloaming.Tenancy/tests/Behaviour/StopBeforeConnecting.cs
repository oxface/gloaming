using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Tenancy.Behaviour;

internal sealed class StopBeforeConnecting : DbConnectionInterceptor
{
    internal static readonly StopBeforeConnecting Instance = new();

    public override InterceptionResult ConnectionOpening(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result
    ) => throw new ConnectionNotOpenedException();

    public override ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default
    ) => throw new ConnectionNotOpenedException();
}
