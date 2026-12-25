using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Gloaming.Messaging.EntityFrameworkCore.Sqlite;

// EF's own SQL for SQLite, with STRICT after each CREATE TABLE of a table that the mapping marks.
// EF has no setting for it. Every other statement stays as EF writes it.
internal sealed class StrictTablesSqlGenerator(
    MigrationsSqlGeneratorDependencies dependencies,
    IRelationalAnnotationProvider annotations
) : SqliteMigrationsSqlGenerator(dependencies, annotations)
{
    // On the entity. The consumer's migrations store it, so its name never changes.
    internal const string StrictAnnotation = "Gloaming:SqliteStrict";

    // What EF puts before the name of the new table while it rebuilds one.
    private const string RebuildPrefix = "ef_temp_";

    protected override void Generate(
        CreateTableOperation operation,
        IModel? model,
        MigrationCommandListBuilder builder,
        bool terminate = true
    )
    {
        if (!IsStrict(operation, model))
        {
            base.Generate(operation, model, builder, terminate);
            return;
        }

        base.Generate(operation, model, builder, terminate: false);
        builder.Append(" STRICT");
        if (terminate)
        {
            builder.AppendLine(Dependencies.SqlGenerationHelper.StatementTerminator);
            EndStatement(builder);
        }
    }

    private static bool IsStrict(CreateTableOperation operation, IModel? model)
    {
        var tables = model?.GetRelationalModel();
        var table = tables?.FindTable(operation.Name, operation.Schema);
        if (table is null && operation.Name.StartsWith(RebuildPrefix, StringComparison.Ordinal))
            table = tables?.FindTable(operation.Name[RebuildPrefix.Length..], operation.Schema);

        return table is not null
            && table.EntityTypeMappings.Any(mapping =>
                mapping.TypeBase.FindAnnotation(StrictAnnotation)?.Value is true
            );
    }
}
