using Gloaming.Messaging.StorageBehaviour;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// Beside the shared cases, databases and a tempdb whose collations differ.
public sealed class TableShapeVerificationTests(SqlServerFixture sqlServer)
    : TableShapeVerificationBehaviour
{
    protected override async Task<TableVerificationHarness> HarnessAsync() =>
        await SqlServerTableVerificationHarness.CreateAsync(sqlServer);

    // A temporary table's columns take tempdb's collation or a contained database's, which is not
    // this database's. In the last two the catalog's names have yet another one, so names and
    // definitions don't compare or concatenate by themselves.
    [Theory]
    [InlineData("COLLATE French_CI_AS")]
    [InlineData("COLLATE French_CI_AS WITH CATALOG_COLLATION = SQL_Latin1_General_CP1_CI_AS")]
    [InlineData("CONTAINMENT = PARTIAL COLLATE French_CI_AS")]
    public async Task Database_WithOtherCollations_PassesVerificationAndMissesNoKeyCollationAndNoIndex(
        string options
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(
            sqlServer,
            options
        );
        foreach (var ddl in harness.Texts)
        {
            var tables = harness.NewTables(ddl);
            Assert.Empty(await harness.DifferencesAsync(ddl, tables, ddl.Create(tables)));

            tables = harness.NewTables(ddl);
            var text = new DdlText(ddl.Create(tables));
            var key = text.Columns.First(column =>
                column.Definition.Contains("COLLATE", StringComparison.Ordinal)
            );
            string[] differences = await harness.DifferencesAsync(
                ddl,
                tables,
                text.With(key, harness.OtherCollation(key.Definition)!)
            );
            Assert.Equal(text.Columns.Count(column => column.Name == key.Name), differences.Length);
            Assert.All(differences, difference =>
                Assert.Contains($"column {key.Name} ", difference, StringComparison.Ordinal)
            );

            foreach (string index in new DdlText(ddl.Create(tables)).IndexKeys)
            {
                tables = harness.NewTables(ddl);
                Assert.Contains(
                    index,
                    Assert.Single(
                        await harness.DifferencesAsync(
                            ddl,
                            tables,
                            new DdlText(ddl.Create(tables)).WithoutIndex(index)
                        )
                    ),
                    StringComparison.Ordinal
                );
            }
        }
    }
}
