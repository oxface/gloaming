using Gloaming.Tests.Infrastructure;

namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// What the verification says of a foreign key beside the shared cases. SQL Server gives a temporary
// table none, so the live key is compared with a declared one.
public sealed class ForeignKeyVerificationTests(SqlServerFixture sqlServer)
{
    private static readonly StorageTable Sets = new("dbo", "sets");
    private static readonly StorageTable Contributions = new("dbo", "contributions");

    private const string Key =
        "(scope_key, work_id, generation_id) REFERENCES [dbo].[sets] (scope_key, work_id, generation_id)";

    // The last one checks new rows again and never looked at the rows from before.
    [Theory]
    [InlineData("ALTER TABLE dbo.contributions NOCHECK CONSTRAINT fk_contributions_set;")]
    [InlineData(
        "ALTER TABLE dbo.contributions NOCHECK CONSTRAINT fk_contributions_set; ALTER TABLE dbo.contributions CHECK CONSTRAINT fk_contributions_set;"
    )]
    public async Task ForeignKey_DisabledOrNotTrusted_FailsVerificationUntilItIsValidated(
        string disable
    )
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);

        string difference = Assert.Single(
            await DifferencesAsync(
                harness,
                SqlServerMessagingSchema.CreateContributionTablesSql(Sets, Contributions) + disable
            )
        );

        Assert.Contains("foreign key", difference, StringComparison.Ordinal);
        Assert.Contains("CHECK CONSTRAINT", difference, StringComparison.Ordinal);
        Assert.Empty(
            await DifferencesAsync(
                harness,
                "ALTER TABLE dbo.contributions WITH CHECK CHECK CONSTRAINT fk_contributions_set;"
            )
        );
    }

    // Each is a key on the same columns to the same table. The first two remove or change
    // contributions, and the last one compares other columns with each other.
    [Theory]
    [InlineData(Key + " ON DELETE CASCADE")]
    [InlineData(Key + " ON UPDATE CASCADE")]
    [InlineData(
        "(scope_key, generation_id, work_id) REFERENCES [dbo].[sets] (scope_key, work_id, generation_id)"
    )]
    public async Task ForeignKey_WithAnotherActionOrOtherColumnPairs_FailsVerification(string key)
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        string sql = SqlServerMessagingSchema.CreateContributionTablesSql(Sets, Contributions);
        Assert.Contains(Key, sql, StringComparison.Ordinal);

        string difference = Assert.Single(
            await DifferencesAsync(harness, sql.Replace(Key, key, StringComparison.Ordinal))
        );

        Assert.Contains("foreign key", difference, StringComparison.Ordinal);
    }

    // The server finds the same table, so the key references the one that the application names.
    [Fact]
    public async Task ReferencedTable_NamedInOtherCase_PassesVerificationWhereTheCatalogIgnoresCase()
    {
        await using var harness = await SqlServerTableVerificationHarness.CreateAsync(sqlServer);
        await harness.ExecuteAsync(
            SqlServerMessagingSchema.CreateContributionTablesSql(Sets, Contributions)
        );

        await SqlServerMessagingSchema.VerifyContributionTablesAsync(
            harness.Connection,
            new("DBO", "SETS"),
            Contributions,
            TestContext.Current.CancellationToken
        );
    }

    private static Task<string[]> DifferencesAsync(
        SqlServerTableVerificationHarness harness,
        string sql
    ) =>
        harness.DifferencesAsync(
            harness.Texts.Single(text => text.Role == "contributions"),
            [Sets, Contributions],
            sql
        );
}
