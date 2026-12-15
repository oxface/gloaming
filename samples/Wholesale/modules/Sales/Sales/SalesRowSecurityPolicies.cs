using Gloaming.Persistence.EntityFrameworkCore.Postgres;
using Gloaming.Samples.Wholesale.Sales.RowSecurity;
using Gloaming.Tenancy;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;

namespace Gloaming.Samples.Wholesale.Sales;

/// <summary>Optional PostgreSQL row security for Sales. Each policy set has its own versioned
/// migration history, applied only by a deployment that selects it, and matches one selected
/// Sales model. The ordinary Sales migrations never install policies.</summary>
public static class SalesRowSecurityPolicies
{
    /// <summary>The PostgreSQL setting that carries the operation's Organization.</summary>
    public const string TenantSetting = "app.tenant_key";

    /// <summary>Applies the profile/draft HTTP policies to seven Sales tables. Run it with the
    /// Sales table owner after the ordinary Sales migrations.</summary>
    public static async Task MigrateHttpAsync(
        string ownerConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnection);

        await using var policies = new SalesHttpPolicyDbContext(
            SalesHttpPolicyDbContext.Options(ownerConnection)
        );
        await policies.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>Certifies the HTTP policies and the restricted runtime login against the model
    /// that <see cref="SalesDatabase.AddSalesDatabase"/> selects with row security. A restrictive
    /// policy on a selected table also fails verification.</summary>
    public static async Task<IReadOnlyList<TenantRowSecurityTable>> VerifyHttpAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, runtimeConnection);
        options.ReplaceService<IModelCustomizer, SalesRowSecurityModelCustomizer>();
        return await VerifyAsync(options.Options, runtimeConnection, cancellationToken);
    }

    /// <summary>Applies the reservation-reply policies to the workflow, inbox and outbox tables.
    /// Run it with the Sales table owner after the ordinary Sales migrations.</summary>
    public static async Task MigrateReplyAsync(
        string ownerConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(ownerConnection);

        await using var policies = new SalesReplyPolicyDbContext(
            SalesReplyPolicyDbContext.Options(ownerConnection)
        );
        await policies.Database.MigrateAsync(cancellationToken);
    }

    /// <summary>Certifies the workflow and inbox policies and the restricted runtime login
    /// against the model that
    /// <see cref="SalesReservationReplyDatabase.AddSalesReservationReplyDatabase"/> selects. A
    /// restrictive policy on a selected table also fails verification. The command-specific
    /// outbox policies are not tenant policies; their host checks them.</summary>
    public static async Task<IReadOnlyList<TenantRowSecurityTable>> VerifyReplyAsync(
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(runtimeConnection);

        var options = new DbContextOptionsBuilder<SalesDbContext>();
        SalesDatabase.Configure(options, runtimeConnection);
        options.ReplaceService<IModelCustomizer, ReservationReplyRowSecurityModelCustomizer>();
        return await VerifyAsync(options.Options, runtimeConnection, cancellationToken);
    }

    private static async Task<IReadOnlyList<TenantRowSecurityTable>> VerifyAsync(
        DbContextOptions<SalesDbContext> options,
        string runtimeConnection,
        CancellationToken cancellationToken
    )
    {
        // The context supplies only the selected model; it runs no command.
        using var tenancy = new TenantContextAccessor();
        await using var model = new SalesDbContext(options, tenancy);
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
