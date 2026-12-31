namespace Gloaming.Messaging.StorageBehaviour;

// That the verification finds each change to each column of each table, by the column's name.
public abstract class ColumnVerificationBehaviour : TableVerificationSuite
{
    // The column that took its place refuses every insert if it is required, and is accepted
    // otherwise.
    [Fact]
    public async Task AnyColumn_UnderAnotherName_FailsVerificationByItsNameAndByTheOtherOnlyIfThatIsRequired()
    {
        await using var harness = await HarnessAsync();
        await ForEachColumnAsync(harness, async (ddl, tables, text, column) =>
        {
            var differences = await harness.DifferencesAsync(ddl, tables, text.Without(column));

            AssertNamed(differences, $"column {column.Name} ");
            Assert.Equal(
                column.IsRequired,
                differences.Any(difference =>
                    difference.Contains($"column {column.Name}_old ", StringComparison.Ordinal)
                )
            );
            return 1;
        });
    }

    [Fact]
    public async Task AddedColumn_RequiredWithoutADefault_FailsVerificationByItsName()
    {
        await using var harness = await HarnessAsync();
        await ForEachColumnAsync(harness, async (ddl, tables, text, column) =>
        {
            // Each required definition of the text, with nothing that belongs to its own name.
            if (!column.IsRequired || column.Definition.Contains('(', StringComparison.Ordinal))
                return 0;

            string definition = column
                .Definition.Replace(" PRIMARY KEY", "", StringComparison.Ordinal)
                .Replace(" UNIQUE", "", StringComparison.Ordinal);
            var differences = await harness.DifferencesAsync(
                ddl,
                tables,
                text.WithColumns([$"region {definition}"])
            );

            Assert.Contains("column region ", Assert.Single(differences), StringComparison.Ordinal);
            return 1;
        });
    }

    [Fact]
    public async Task AnyColumn_WithAnotherTypeOrLength_FailsVerificationByItsName()
    {
        await using var harness = await HarnessAsync();
        await ForEachColumnAsync(harness, async (ddl, _, text, column) =>
        {
            int changes = 0;
            foreach (string definition in harness.OtherTypes(column.Definition))
            {
                var tables = harness.NewTables(ddl);
                AssertNamed(
                    await harness.DifferencesAsync(
                        ddl,
                        tables,
                        new DdlText(ddl.Create(tables)).With(column, definition)
                    ),
                    $"column {column.Name} "
                );
                changes++;
            }

            return changes;
        });
    }

    [Fact]
    public Task AnyColumn_WithAnotherCollation_FailsVerificationByItsName() =>
        AssertColumnChangeAsync((harness, _, column) => harness.OtherCollation(column.Definition));

    // A tenant key may be tightened; the application's additions prove it.
    [Fact]
    public Task AnyColumnButTheTenantKey_WithOtherNullability_FailsVerificationByItsName() =>
        AssertColumnChangeAsync(
            (_, text, column) =>
                text.IsInPrimaryKey(column) || column.Name == "tenant_key"
                    ? null
                    : column.OtherNullability
        );

    [Fact]
    public Task AnyColumn_WithoutItsDefault_FailsVerificationByItsName() =>
        AssertColumnChangeAsync((_, _, column) => column.WithoutDefault);

    private async Task AssertColumnChangeAsync(
        Func<TableVerificationHarness, DdlText, DdlText.Column, string?> change
    )
    {
        await using var harness = await HarnessAsync();
        await ForEachColumnAsync(harness, async (ddl, tables, text, column) =>
        {
            if (
                change(harness, text, column) is not { } definition
                || definition == column.Definition
            )
                return 0;

            var differences = await harness.DifferencesAsync(
                ddl,
                tables,
                text.With(column, definition)
            );

            // Each table's column by a line of its own.
            Assert.Equal(
                text.Columns.Count(other => other.Name == column.Name),
                differences.Count(difference =>
                    difference.Contains($"column {column.Name} ", StringComparison.Ordinal)
                )
            );
            return 1;
        });
    }

    // Runs the scenario for each column on new table names, and fails if it applied to none.
    private static async Task ForEachColumnAsync(
        TableVerificationHarness harness,
        Func<VerifiedDdl, IReadOnlyList<StorageTable>, DdlText, DdlText.Column, Task<int>> scenario
    )
    {
        int applied = 0;
        foreach (var ddl in harness.Texts)
        {
            int columns = new DdlText(ddl.Create(harness.NewTables(ddl))).Columns.Count;
            for (int index = 0; index < columns; index++)
            {
                var tables = harness.NewTables(ddl);
                var text = new DdlText(ddl.Create(tables));
                applied += await scenario(ddl, tables, text, text.Columns[index]);
            }
        }

        Assert.NotEqual(0, applied);
    }
}
