namespace Gloaming.Messaging.StorageBehaviour;

// That the verification finds each missing or changed key, check and index, by its columns.
public abstract class ConstraintAndIndexVerificationBehaviour : TableVerificationSuite
{
    [Fact]
    public Task AnyKeyOrCheck_MissingOrChanged_FailsVerificationByItsColumns() =>
        AssertBrokenAsync(text => text.BrokenConstraints());

    [Fact]
    public Task AnyIndex_MissingOrChanged_FailsVerificationByItsColumns() =>
        AssertBrokenAsync(text => text.BrokenIndexes());

    private async Task AssertBrokenAsync(Func<DdlText, IEnumerable<DdlText.Broken>> broken)
    {
        await using var harness = await HarnessAsync();
        foreach (var ddl in harness.Texts)
        {
            // The number of breaks doesn't depend on the tables' names.
            int count = broken(new(ddl.Create(harness.NewTables(ddl)))).Count();
            for (int index = 0; index < count; index++)
            {
                var tables = harness.NewTables(ddl);
                var each = broken(new(ddl.Create(tables))).ElementAt(index);

                var differences = await harness.DifferencesAsync(ddl, tables, each.Sql);

                Assert.True(
                    each.Count == differences.Length,
                    $"{each.Count} expected of{Environment.NewLine}{each.Sql}{Environment.NewLine}{string.Join('\n', differences)}"
                );
                AssertNamed(differences, [.. each.Names]);
            }
        }

        Assert.Contains(harness.Texts, ddl =>
            broken(new(ddl.Create(harness.NewTables(ddl)))).Any()
        );
    }
}
