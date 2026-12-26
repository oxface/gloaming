namespace Gloaming.Messaging.StorageBehaviour;

// What the verification says of a table as a whole: one of this version's text, one with the
// application's own additions, none at all, and one in an earlier shape.
public abstract class TableShapeVerificationBehaviour : TableVerificationSuite
{
    [Fact]
    public async Task LiveTable_FromThisVersionsText_PassesVerification()
    {
        await using var harness = await HarnessAsync();
        foreach (var ddl in harness.Texts)
        {
            var tables = harness.NewTables(ddl);
            Assert.Empty(await harness.DifferencesAsync(ddl, tables, ddl.Create(tables)));
        }
    }

    [Fact]
    public async Task LiveTable_WithTheApplicationsOwnAdditions_PassesVerification()
    {
        await using var harness = await HarnessAsync();
        foreach (var ddl in harness.Texts)
        {
            var tables = harness.NewTables(ddl);
            var text = new DdlText(ddl.Create(tables));
            if (text.Columns.SingleOrDefault(column => column.Name == "tenant_key") is { } tenant)
                text = new(text.With(tenant, tenant.OtherNullability));
            string sql = string.Join(
                '\n',
                [
                    text.WithColumns(harness.AcceptedColumns),
                    .. text.QuotedTables().Take(1).SelectMany(harness.AcceptedStatements),
                ]
            );

            Assert.Empty(await harness.DifferencesAsync(ddl, tables, sql));
        }
    }

    [Fact]
    public async Task LiveTable_ThatDoesNotExist_FailsVerificationByItsName()
    {
        await using var harness = await HarnessAsync();
        foreach (var ddl in harness.Texts)
            Assert.Equal(
                ddl.Tables,
                (await harness.DifferencesAsync(ddl, harness.NewTables(ddl), "SELECT 1")).Length
            );
    }

    // An outbox as an application could have left it behind: a column under an older name, one that
    // was never added, and no claim index.
    [Fact]
    public async Task TableInAnEarlierShape_WithSeveralDifferences_FailsVerificationWithAllInOneException()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts.Single(text => text.Role == "outbox");
        var tables = harness.NewTables(ddl);
        var text = new DdlText(ddl.Create(tables));
        text = new(text.WithoutIndex("available_at, queued_at"));
        text = new(text.WithoutCheck("redrive_count > 0"));
        text = new(text.Rename("last_redriven_at", "last_retried_at"));

        var differences = await harness.DifferencesAsync(
            ddl,
            tables,
            text.Rename("route_key", "destination")
        );

        AssertNamed(differences, "column route_key ");
        AssertNamed(differences, "column destination ");
        AssertNamed(differences, "column last_redriven_at ");
        AssertNamed(differences, "check constraint", "redrive_count", "last_redriven_at");
        AssertNamed(differences, "index", "available_at", "queued_at");
        AssertNamed(differences, "index", "route_key", "dead_lettered_at");
        AssertNamed(differences, "index", "route_key", "dispatched_at");
        Assert.Equal(7, differences.Length);
    }
}
