using System.Data.Common;
using System.Text.RegularExpressions;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>What every store's <c>VerifyTableAsync</c> finds in its receipt table. The connection
/// rules and the comparison itself are shared with the Messaging tables, whose suites prove
/// them.</summary>
public abstract class ReceiptTableBehaviour(ReceiptHarness harness) : IAsyncLifetime
{
    private static readonly string[] Columns =
    [
        "scope_key",
        "operation",
        "operation_id",
        "format_version",
        "input",
        "result",
        "retained_at",
    ];

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await harness.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return harness.DisposeAsync();
    }

    [Fact]
    public async Task LiveTable_FromTheStoresText_PassesVerification()
    {
        await using var connection = await harness.OpenAsync(Token);

        await harness.VerifyTableAsync(connection, Token);
    }

    [Fact]
    public async Task LiveTable_ThatDoesNotExist_FailsVerificationByItsName()
    {
        await using var connection = await harness.OpenAsync(Token);
        await ExecuteAsync(connection, $"DROP TABLE {harness.ReceiptTable}");

        Assert.Single(await DifferencesAsync(connection));
    }

    // Every column but the time is required without a default, so the one that took its place is
    // reported too.
    [Fact]
    public async Task AnyColumn_UnderAnotherName_FailsVerificationByTheMissingName()
    {
        await using var connection = await harness.OpenAsync(Token);
        foreach (string column in Columns)
        {
            await RecreateAsync(
                connection,
                Regex.Replace(harness.Receipts.CreateTableSql(), $@"\b{column}\b", column + "_old")
            );

            var differences = await DifferencesAsync(connection);

            Assert.Contains(differences, line => Names(line, $"column {column} "));
            Assert.Equal(
                column != "retained_at",
                differences.Any(line => Names(line, $"column {column}_old "))
            );
        }
    }

    [Fact]
    public async Task LiveTable_BrokenInAnyListedWay_FailsVerificationByThatDifference()
    {
        await using var connection = await harness.OpenAsync(Token);
        Assert.NotEmpty(harness.BrokenTables);
        foreach (var broken in harness.BrokenTables)
        {
            string text = harness.Receipts.CreateTableSql();
            string sql = broken.Apply(text);
            Assert.NotEqual(text, sql);
            await RecreateAsync(connection, sql);

            var differences = await DifferencesAsync(connection);

            Assert.True(
                differences.Length == 1 && broken.Names.All(name => Names(differences[0], name)),
                $"{broken} gave {string.Join('\n', differences)}"
            );
        }
    }

    // The verification compares no names: a migration can name a constraint as it likes, and the
    // database names one that has none.
    [Fact]
    public async Task LiveTable_WhoseConstraintsHaveOtherNamesOrNone_PassesVerification()
    {
        await using var connection = await harness.OpenAsync(Token);
        foreach (bool named in new[] { true, false })
        {
            int constraints = 0;
            string Name() => named ? $"CONSTRAINT another_{constraints} " : "";
            string sql = Regex.Replace(
                harness.Receipts.CreateTableSql(),
                @"(?:CONSTRAINT \S+ )?(PRIMARY KEY|CHECK|DEFAULT) ",
                match =>
                {
                    constraints++;
                    return $"{Name()}{match.Groups[1]} ";
                }
            );
            Assert.True(constraints > 1, sql);
            Assert.Equal(named ? constraints : 0, Regex.Count(sql, @"\bCONSTRAINT\b"));
            await RecreateAsync(connection, sql);

            await harness.VerifyTableAsync(connection, Token);
        }
    }

    // The reported differences, each of which names the table; none when the verification passes.
    private async Task<string[]> DifferencesAsync(DbConnection connection)
    {
        try
        {
            await harness.VerifyTableAsync(connection, Token);
            return [];
        }
        catch (InvalidOperationException failure)
        {
            string[] differences = failure.Message.Split('\n')[1..];
            Assert.NotEmpty(differences);
            Assert.All(differences, line => Assert.True(Names(line, harness.VerifiedName), line));
            return differences;
        }
    }

    private Task RecreateAsync(DbConnection connection, string sql) =>
        ExecuteAsync(connection, $"DROP TABLE {harness.ReceiptTable};\n{sql}");

    private static async Task ExecuteAsync(DbConnection connection, string sql)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Token);
    }

    private static bool Names(string line, string name) =>
        line.Contains(name, StringComparison.Ordinal);
}
