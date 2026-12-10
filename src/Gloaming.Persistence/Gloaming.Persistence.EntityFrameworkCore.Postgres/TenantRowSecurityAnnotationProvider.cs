// ADR 0041 extends Npgsql's annotation provider, as Npgsql does for its own table features. That
// type is in Npgsql's internal namespace, so the pinned Npgsql version's proofs cover it.
#pragma warning disable EF1001
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata.Internal;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// Exposes the Gloaming:TenantRowSecurity entity annotation on the relational table, so EF's model
// differ carries it into CreateTable and AlterTable operations. The current model carries the value
// the scaffolding convention computed; a snapshot or migration target model carries the stored one.
internal sealed class TenantRowSecurityAnnotationProvider(
    RelationalAnnotationProviderDependencies dependencies
) : NpgsqlAnnotationProvider(dependencies)
{
    public override IEnumerable<IAnnotation> For(ITable table, bool designTime)
    {
        foreach (var annotation in base.For(table, designTime))
            yield return annotation;

        if (!designTime || Stored(table) is not { } stored)
            yield break;

        var policy = TenantRowSecurityPolicy.Parse(stored.Value)!;
        if (
            table.FindColumn(policy.Column) is not { } column
            || !TenantRowSecurityExtensions.SupportsStoreType(
                policy.ColumnType,
                column.StoreTypeMapping.StoreTypeNameBase
            )
        )
            throw new InvalidOperationException(
                $"The tenant row security policy of table '{table.SchemaQualifiedName}' needs a mapped {policy.ColumnType} column '{policy.Column}'."
            );

        yield return stored;
    }

    internal static IAnnotation? Stored(ITable table) =>
        table
            .EntityTypeMappings.First()
            .TypeBase.FindAnnotation(TenantRowSecurityPolicy.Annotation);
}
