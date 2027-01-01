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

    // The contributions reference the sets they were verified with, not another application's.
    [Fact]
    public async Task ContributionForeignKey_ToAnotherSetsTable_FailsVerificationByTheTableItNeeds()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts.Single(text => text.Role == "contributions");
        string schema = harness.NewTables(ddl)[0].Schema;
        StorageTable[] tables = [new(schema, "own_sets"), new(schema, "contributions")];
        StorageTable[] others = [new(schema, "other_sets"), new(schema, "other_contributions")];

        string difference = Assert.Single(
            await harness.DifferencesAsync(
                ddl,
                tables,
                ddl.Create([others[0], tables[1]]) + '\n' + ddl.Create([tables[0], others[1]])
            )
        );

        Assert.Contains("foreign key", difference, StringComparison.Ordinal);
        Assert.Contains("own_sets", difference, StringComparison.Ordinal);
    }

    // Both enforce the same, and an existing table can often take only one of them.
    [Fact]
    public async Task UniqueConstraintOrIndex_InPlaceOfTheOther_PassesVerification()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts.Single(text => text.Role == harness.UniqueRole);
        var tables = harness.NewTables(ddl);
        string sql = ddl.Create(tables);
        string other = harness.WithOtherUniqueForm(sql);
        Assert.NotEqual(sql, other);

        Assert.Empty(await harness.DifferencesAsync(ddl, tables, other));
    }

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
