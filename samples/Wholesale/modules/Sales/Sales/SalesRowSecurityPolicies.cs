using Gloaming.Tenancy;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Npgsql;

namespace Gloaming.Samples.Wholesale.Sales;

/// <summary>PostgreSQL row security for Sales. The policies match the selected Sales model and
/// are applied from it, only by the deployment that selects it. The ordinary Sales migrations
/// never install policies.</summary>
public static class SalesRowSecurityPolicies
{
    /// <summary>The PostgreSQL setting that carries the operation's Organization.</summary>
    public const string TenantSetting = "app.tenant_key";

    /// <summary>Applies the HTTP policies to the eight Sales tables that
    /// <see cref="SalesDatabase.AddSalesHttpDatabase"/> selects. Run it with the
    /// Sales table owner after the ordinary Sales migrations.</summary>
    public static async Task ApplyHttpAsync(
        string ownerConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnection);

        using var tenancy = new TenantContextAccessor();
        await using var sales = Selected(ownerConnection, tenancy);
        await TenantRls.ApplyAsync(sales, cancellationToken);
    }

    /// <summary>Certifies the HTTP policies and the restricted runtime login against the model
    /// that <see cref="SalesDatabase.AddSalesHttpDatabase"/> selects. A restrictive
    /// policy on a selected table also fails verification.</summary>
    public static async Task<IReadOnlyList<TenantRlsTable>> VerifyHttpAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        using var tenancy = new TenantContextAccessor();
        await using var model = Selected(runtimeConnection, tenancy);
        await using var connection = new NpgsqlConnection(runtimeConnection);
        await connection.OpenAsync(cancellationToken);
        IReadOnlyList<TenantRlsTable> tables = await TenantRls.VerifyAsync(
            model,
            connection,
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

    // A Sales context whose model selects the policies. Applying runs commands on its
    // connection; verifying uses only its model.
    private static SalesDbContext Selected(string connection, TenantContextAccessor tenancy)
    {
        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, connection);
        options.ReplaceService<IModelCustomizer, SalesRowSecurityModelCustomizer>();
        return new SalesDbContext(options.Options, tenancy);
    }
}
