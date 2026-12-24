using System.Transactions;

namespace Gloaming.Messaging.StorageBehaviour;

// What every database's Verify… methods promise, for each of the package's tables. The scenarios
// break the DDL text itself, one line at a time, so a column, key, check or index that a later
// version adds is covered without a change here. Each scenario runs all its tables on one connection,
// so a temporary table left behind would fail the next one.
public abstract class TableVerificationBehaviour
{
    protected abstract Task<TableVerificationHarness> HarnessAsync();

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

    [Fact]
    public Task AnyKeyOrCheck_MissingOrChanged_FailsVerificationByItsColumns() =>
        AssertBrokenAsync(text => text.BrokenConstraints());

    [Fact]
    public Task AnyIndex_MissingOrChanged_FailsVerificationByItsColumns() =>
        AssertBrokenAsync(text => text.BrokenIndexes());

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

    [Fact]
    public async Task OpenTransaction_OnTheConnection_IsRejectedAndStaysUsable()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        var token = TestContext.Current.CancellationToken;
        await using (var transaction = await harness.Connection.BeginTransactionAsync(token))
        {
            await using var create = harness.Connection.CreateCommand();
            create.Transaction = transaction;
            create.CommandText = ddl.Create(tables);
            await create.ExecuteNonQueryAsync(token);

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ddl.Verify(harness.Connection, tables, token)
            );
            await transaction.CommitAsync(token);
        }

        await ddl.Verify(harness.Connection, tables, token);
    }

    // The driver doesn't know a transaction that a migration script began. Its rows and the
    // transaction itself outlive the refusal.
    [Fact]
    public async Task TransactionBegunAsText_OnTheConnection_IsRejectedAndKeepsItsWork()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        await harness.ExecuteAsync("CREATE TABLE orders (id int NOT NULL)");
        await harness.ExecuteAsync(harness.BeginSql);
        await harness.ExecuteAsync(
            ddl.Create(tables) + "\nINSERT INTO orders VALUES (1), (2), (3);"
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken)
        );

        await harness.ExecuteAsync("COMMIT");
        Assert.Equal(3, await harness.CountAsync("SELECT count(*) FROM orders"));
        await ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AmbientTransaction_AroundTheVerification_IsRejected()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        await harness.ExecuteAsync(ddl.Create(tables));

        using (new TransactionScope(TransactionScopeAsyncFlowOption.Enabled))
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ddl.Verify(harness.Connection, tables, TestContext.Current.CancellationToken)
            );
    }

    [Fact]
    public async Task TemporaryTable_AfterAPassedAndAFailedVerification_IsGone()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var live = harness.NewTables(ddl);

        Assert.Empty(await harness.DifferencesAsync(ddl, live, ddl.Create(live)));
        Assert.Equal(0, await harness.CountAsync(harness.TemporaryTablesSql));
        Assert.NotEmpty(await harness.DifferencesAsync(ddl, harness.NewTables(ddl), "SELECT 1"));
        Assert.Equal(0, await harness.CountAsync(harness.TemporaryTablesSql));
    }

    [Fact]
    public async Task ClosedConnection_ForTheVerification_IsRejected()
    {
        await using var harness = await HarnessAsync();
        await using var connection = await harness.OpenAsync();
        await connection.CloseAsync();
        foreach (var ddl in harness.Texts)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ddl.Verify(
                    connection,
                    harness.NewTables(ddl),
                    TestContext.Current.CancellationToken
                )
            );
    }

    // Several replicas of an application that verify its tables when they start.
    [Fact]
    public async Task Verifications_OnSeveralConnectionsAtOnce_AllPass()
    {
        await using var harness = await HarnessAsync();
        var ddl = harness.Texts[0];
        var tables = harness.NewTables(ddl);
        await harness.ExecuteAsync(ddl.Create(tables));

        await Task.WhenAll(
            Enumerable
                .Range(0, 6)
                .Select(async _ =>
                {
                    await using var connection = await harness.OpenAsync();
                    for (int round = 0; round < 10; round++)
                        await ddl.Verify(connection, tables, TestContext.Current.CancellationToken);
                })
        );
    }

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
                text.WithOnly(column, definition)
            );

            AssertNamed(differences, $"column {column.Name} ");
            return 1;
        });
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

    // One difference names everything its reader must act on.
    private static void AssertNamed(IEnumerable<string> differences, params string[] names) =>
        Assert.Contains(differences, difference =>
            names.All(name => difference.Contains(name, StringComparison.Ordinal))
        );
}
