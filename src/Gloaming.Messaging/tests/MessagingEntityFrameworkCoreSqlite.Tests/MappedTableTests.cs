using Gloaming.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.EntityFrameworkCore.Sqlite;
using Gloaming.Messaging.MappingBehaviour;
using Gloaming.Messaging.Sqlite;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;

namespace Gloaming.Messaging.EntityFrameworkCoreSqlite.Tests;

// What only SQLite has: STRICT tables, one schema, and an ALTER that rebuilds the table.
public sealed class MappedTableTests(SqliteFixture sqlite)
    : MappedTableBehaviour(new SqliteMappedTableHarness(sqlite))
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // SQLite ignores the case of a schema, and a snapshot always stores main.
    [Fact]
    public void MappedTable_InTheSchemaMainInAnotherCase_IsMarkedStrictUnderMain() =>
        Assert.All(Tables, ddl =>
        {
            using var context = MappingContext.Create(
                options => options.UseSqlite("Data Source=:memory:").UseSqliteStrictTables(),
                model => ddl.Map(model, new("MAIN", "work"), new("MAIN", "parts"))
            );
            var entities = context.GetService<IDesignTimeModel>().Model.GetEntityTypes().ToArray();

            Assert.NotEmpty(entities);
            Assert.All(entities, entity =>
            {
                Assert.EndsWith($":main.{entity.GetTableName()}", entity.Name);
                Assert.Equal("Gloaming:SqliteStrict True", Assert.Single(Marks(entity)));
            });
        });

    [Fact]
    public void MappedTable_InAContextWithoutUseSqliteStrictTables_IsRejected() =>
        Assert.All(Tables, ddl =>
        {
            using var context = MappingContext.Create(
                options => options.UseSqlite("Data Source=:memory:"),
                model => ddl.Map(model, new("main", "work"), new("main", "parts"))
            );

            var failure = Assert.Throws<InvalidOperationException>(() => context.Model);

            Assert.Contains("UseSqliteStrictTables()", failure.Message, StringComparison.Ordinal);
        });

    // EF drops the old table of the sets, to which the contributions refer.
    [Fact]
    public async Task ContributionSets_RebuiltByAMigration_PassVerificationWithTheirContributions()
    {
        const string workId = "b7ad6b71-6920-4331-8c5b-1f0e2d3c4b5a";
        const string generationId = "0af76519-16cd-43dd-8448-eb211c80319c";
        StorageTable sets = new("main", "sets"),
            parts = new("main", "parts");
        Action<ModelBuilder> newer = model => model.ConfigureSqliteContributionTables(sets, parts);
        Action<ModelBuilder> older = model =>
        {
            newer(model);
            model
                .Entity("Gloaming.ContributionSet:main.sets")
                .Metadata.RemoveCheckConstraint("ck_contribution_set_state");
        };
        await using var connection = MemoryDatabase.Open();
        connection.Upgrade(older: null, older);
        connection.Execute(
            $$"""
            INSERT INTO sets (scope_key, work_id, generation_id, expected, completion, state)
            VALUES ('s', '{{workId}}', '{{generationId}}', '[]', '{}', 1);
            INSERT INTO parts
                (scope_key, work_id, generation_id, contributor_id, name, schema_version, payload)
            VALUES ('s', '{{workId}}', '{{generationId}}', 'c', 'n', 1, '{}');
            """
        );

        connection.Upgrade(older, newer);

        await SqliteMessagingSchema.VerifyContributionTablesAsync(connection, sets, parts, Token);
        Assert.Equal(
            [$"s {workId} {generationId} c"],
            connection.Read(
                """
                SELECT concat_ws(' ', scope_key, work_id, generation_id, contributor_id)
                FROM sets JOIN parts USING (scope_key, work_id, generation_id)
                """
            )
        );
    }

    private static IEnumerable<string> Marks(IEntityType entity) =>
        entity
            .GetAnnotations()
            .Where(annotation => annotation.Name.StartsWith("Gloaming:", StringComparison.Ordinal))
            .Select(annotation => $"{annotation.Name} {annotation.Value}");
}
