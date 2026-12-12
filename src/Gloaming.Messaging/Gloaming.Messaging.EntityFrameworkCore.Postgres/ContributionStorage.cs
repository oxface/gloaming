using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

internal sealed class ContributionStorage
{
    internal string SetsTable { get; }

    internal ContributionStorage(DbContext database)
    {
        _ = new DueIntentStorage(database);
        var set = Mapped(database, typeof(ContributionSetRecord));
        var content = Mapped(database, typeof(ContributionRecord));
        string schema = set.GetSchema()!;
        string setsTable = set.GetTableName()!;
        string contributionsTable = content.GetTableName()!;
        void Configure(ModelBuilder model) =>
            model.ConfigurePostgresContributions(schema, setsTable, contributionsTable);
        PostgresProvidedTable.RequireMapping<ContributionSetRecord>(
            database,
            nameof(PostgresContributionConfiguration.ConfigurePostgresContributions),
            Configure
        );
        PostgresProvidedTable.RequireMapping<ContributionRecord>(
            database,
            nameof(PostgresContributionConfiguration.ConfigurePostgresContributions),
            Configure
        );

        if (
            set.GetDeclaredQueryFilters().Count != 0
            || content.GetDeclaredQueryFilters().Count != 0
            || database
                .Model.FindEntityType(typeof(OutboxMessageRecord))!
                .GetDeclaredQueryFilters()
                .Count != 0
        )
            throw new InvalidOperationException(
                "Contribution sets, contributions and the outbox they release into accept no query filters."
            );

        SetsTable = database
            .GetService<ISqlGenerationHelper>()
            .DelimitIdentifier(setsTable, schema);
    }

    private static IEntityType Mapped(DbContext database, Type type)
    {
        var entity = database.Model.FindEntityType(type);
        if (
            entity?.FindAnnotation(PostgresContributionConfiguration.Capability)?.Value is not true
            || entity.GetTableName() is not { } table
            || entity.GetSchema() is not { } schema
        )
            throw new InvalidOperationException(
                "ConfigurePostgresContributions must map both provided records."
            );

        PostgresDueIntentConfiguration.ValidateIdentifier(schema, nameof(schema));
        PostgresDueIntentConfiguration.ValidateIdentifier(table, nameof(table));
        return entity;
    }
}
