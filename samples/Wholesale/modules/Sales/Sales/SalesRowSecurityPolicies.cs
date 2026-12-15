using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Samples.Wholesale.Sales;

/// <summary>Optional PostgreSQL row security for Sales. Each policy set matches one selected
/// Sales model and is applied only by a deployment that selects it, from that model. The
/// ordinary Sales migrations never install policies.</summary>
public static class SalesRowSecurityPolicies
{
    /// <summary>The PostgreSQL setting that carries the operation's Organization.</summary>
    public const string TenantSetting = "app.tenant_key";

    /// <summary>Applies the profile/draft HTTP policies to the seven Sales tables that
    /// <see cref="SalesDatabase.AddSalesDatabase"/> selects with row security. Run it with the
    /// Sales table owner after the ordinary Sales migrations.</summary>
    public static async Task ApplyHttpAsync(
        string ownerConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnection);

        using var tenancy = new TenantContextAccessor();
        await using var sales = Selected<SalesRowSecurityModelCustomizer>(ownerConnection, tenancy);
        await TenantRowSecurityInventory.ApplyAsync(sales, cancellationToken);
    }

    /// <summary>Certifies the HTTP policies and the restricted runtime login against the model
    /// that <see cref="SalesDatabase.AddSalesDatabase"/> selects with row security. A restrictive
    /// policy on a selected table also fails verification.</summary>
    public static Task<IReadOnlyList<TenantRowSecurityTable>> VerifyHttpAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    ) => VerifyAsync<SalesRowSecurityModelCustomizer>(runtimeConnection, cancellationToken);

    /// <summary>Applies the reservation-reply policies: the workflow and inbox policies from
    /// the model that
    /// <see cref="SalesReservationReplyDatabase.AddSalesReservationReplyDatabase"/> selects, and
    /// the command-specific outbox policies of their own migration history. Run it with the Sales
    /// table owner after the ordinary Sales migrations.</summary>
    public static async Task ApplyReplyAsync(
        string ownerConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnection);

        using var tenancy = new TenantContextAccessor();
        await using (
            var sales = Selected<ReservationReplyRowSecurityModelCustomizer>(
                ownerConnection,
                tenancy
            )
        )
            await TenantRowSecurityInventory.ApplyAsync(sales, cancellationToken);

        await using var outbox = new SalesReplyPolicyDbContext(
            SalesReplyPolicyDbContext.Options(ownerConnection)
        );
        await outbox.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>Certifies the workflow and inbox policies and the restricted runtime login
    /// against the model that
    /// <see cref="SalesReservationReplyDatabase.AddSalesReservationReplyDatabase"/> selects. A
    /// restrictive policy on a selected table also fails verification. The command-specific
    /// outbox policies are not tenant policies; their host checks them.</summary>
    public static Task<IReadOnlyList<TenantRowSecurityTable>> VerifyReplyAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    ) =>
        VerifyAsync<ReservationReplyRowSecurityModelCustomizer>(
            runtimeConnection,
            cancellationToken
        );

    // A Sales context whose model selects one policy set. Applying runs commands on its
    // connection; verifying uses only its model.
    private static SalesDbContext Selected<TCustomizer>(
        string connection,
        TenantContextAccessor tenancy
    )
        where TCustomizer : IModelCustomizer
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, connection);
        options.ReplaceService<IModelCustomizer, TCustomizer>();
        return new SalesDbContext(options.Options, tenancy);
    }

    private static async Task<IReadOnlyList<TenantRowSecurityTable>> VerifyAsync<TCustomizer>(
        string runtimeConnection,
        CancellationToken cancellationToken
    )
        where TCustomizer : IModelCustomizer
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        using var tenancy = new TenantContextAccessor();
        await using var model = Selected<TCustomizer>(runtimeConnection, tenancy);
        IReadOnlyList<TenantRowSecurityTable> tables = await TenantRowSecurityInventory.VerifyAsync(
            model,
            runtimeConnection,
            cancellationToken
        );

        // The library reports restrictive policies for review. Sales deploys none, so any
        // restrictive policy on a selected table is unreviewed and fails verification.
        string[] restricted =
        [
            .. tables
                .Where(table => table.RestrictivePolicies.Count > 0)
                .Select(table => $"{table.Table} ({string.Join(", ", table.RestrictivePolicies)})"),
        ];
        if (restricted.Length > 0)
            throw new InvalidOperationException(
                $"Sales tables have unreviewed restrictive policies: {string.Join("; ", restricted)}."
            );

        return tables;
    }
}
