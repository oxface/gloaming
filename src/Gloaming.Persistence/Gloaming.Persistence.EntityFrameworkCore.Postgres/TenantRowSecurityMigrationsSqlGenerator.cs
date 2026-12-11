// The constructor dependency of Npgsql's generator is in Npgsql's internal namespace, so the
// pinned Npgsql version's proofs cover it.
#pragma warning disable EF1001
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Infrastructure.Internal;
using Npgsql.EntityFrameworkCore.PostgreSQL.Migrations;

namespace Gloaming.Persistence.EntityFrameworkCore.Postgres;

// Turns the Gloaming:TenantRowSecurity annotation of CreateTable and AlterTable operations into
// policy SQL. Npgsql generates every operation unchanged; this adds commands before and after them.
//
// EF orders column drops before table alterations, and PostgreSQL refuses to drop or retype a
// column a policy uses. So each existing table whose policy changes, or whose policy column is
// altered, loses its gloaming_tenant and gloaming_tenant_exempt policies before the migration's
// other commands, under the name it has before any rename. Policies are created after every
// other command, when the final columns exist. Dropping a table drops its policies.
internal sealed class TenantRowSecurityMigrationsSqlGenerator(
    MigrationsSqlGeneratorDependencies dependencies,
    INpgsqlSingletonOptions npgsqlSingletonOptions
) : NpgsqlMigrationsSqlGenerator(dependencies, npgsqlSingletonOptions)
{
    public override IReadOnlyList<MigrationCommand> Generate(
        IReadOnlyList<MigrationOperation> operations,
        IModel? model = null,
        MigrationsSqlGenerationOptions options = MigrationsSqlGenerationOptions.Default
    )
    {
        ArgumentNullException.ThrowIfNull(operations);

        var (before, after) = Plan(operations, model);
        var commands = base.Generate(operations, model, options);
        return before.Count == 0 && after.Count == 0
            ? commands
            : [.. Commands(before), .. commands, .. Commands(after)];
    }

    private static (List<string> Before, List<string> After) Plan(
        IReadOnlyList<MigrationOperation> operations,
        IModel? model
    )
    {
        var before = new List<string>();
        var after = new List<string>();
        var handled = new HashSet<(string?, string)>();
        foreach (var operation in operations)
        {
            switch (operation)
            {
                case CreateTableOperation create
                    when TenantRowSecurityPolicy.Parse(create[TenantRowSecurityPolicy.Annotation])
                        is { } policy:
                    after.Add(Enable(create.Schema, create.Name, policy));
                    break;

                case AlterTableOperation alter:
                    var old = TenantRowSecurityPolicy.Parse(
                        alter.OldTable[TenantRowSecurityPolicy.Annotation]
                    );
                    var current = TenantRowSecurityPolicy.Parse(
                        alter[TenantRowSecurityPolicy.Annotation]
                    );
                    if (old == current || !handled.Add((alter.Schema, alter.Name)))
                        break;

                    // Adding the annotation also replaces a policy that the explicit helpers created.
                    string existing = Original(operations, alter.Schema, alter.Name);
                    if (current is null)
                    {
                        before.Add(
                            TenantRowSecurityExtensions.DisableSql(existing, ifExists: true)
                        );
                        break;
                    }

                    before.Add(TenantRowSecurityExtensions.DropPolicySql(existing, ifExists: true));
                    after.Add(Enable(alter.Schema, alter.Name, current));
                    break;
            }
        }

        // An altered policy column whose table keeps its policy: the target model names it.
        foreach (var alter in operations.OfType<AlterColumnOperation>())
        {
            if (
                Existed(operations, alter.Schema, alter.Table)
                && Current(model, alter.Schema, alter.Table) is { } policy
                && policy.Column == alter.Name
                && handled.Add((alter.Schema, alter.Table))
            )
            {
                before.Add(
                    TenantRowSecurityExtensions.DropPolicySql(
                        Original(operations, alter.Schema, alter.Table),
                        ifExists: true
                    )
                );
                after.Add(Enable(alter.Schema, alter.Table, policy));
            }
        }

        return (before, after);
    }

    private static string Enable(string? schema, string table, TenantRowSecurityPolicy policy) =>
        TenantRowSecurityExtensions.EnableSql(
            TenantRowSecurityExtensions.Table(table, schema),
            TenantRowSecurityExtensions.Predicate(policy.Column, policy.Setting, policy.ColumnType),
            policy.ExemptRoles
        );

    // The table's name before this migration's renames run.
    private static string Original(
        IReadOnlyList<MigrationOperation> operations,
        string? schema,
        string table
    )
    {
        var rename = operations
            .OfType<RenameTableOperation>()
            .LastOrDefault(rename =>
                (rename.NewName ?? rename.Name) == table
                && (rename.NewSchema ?? rename.Schema) == schema
            );
        return rename is null
            ? TenantRowSecurityExtensions.Table(table, schema)
            : TenantRowSecurityExtensions.Table(rename.Name, rename.Schema);
    }

    private static bool Existed(
        IReadOnlyList<MigrationOperation> operations,
        string? schema,
        string table
    ) =>
        !operations.Any(operation =>
            operation is CreateTableOperation create
            && create.Name == table
            && create.Schema == schema
        );

    private static TenantRowSecurityPolicy? Current(IModel? model, string? schema, string table) =>
        model?.GetRelationalModel().FindTable(table, schema) is { } mapped
            ? TenantRowSecurityPolicy.Parse(
                TenantRowSecurityAnnotationProvider.Stored(mapped)?.Value
            )
            : null;

    private IReadOnlyList<MigrationCommand> Commands(List<string> statements)
    {
        var builder = new MigrationCommandListBuilder(Dependencies);
        foreach (string sql in statements)
            builder.Append(sql).EndCommand();

        return builder.GetCommandList();
    }
}
