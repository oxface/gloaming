namespace Gloaming.Messaging.SqlServer.IntegrationTests;

// SQL Server holds identifiers of at most 128 characters.
public sealed class IdentifierLimitTests
{
    [Fact]
    public void TableName_AtTheIdentifierLimitOrOneOver_IsAdmittedOnlyAtTheLimit()
    {
        var tooLong = new StorageTable("billing", new string('t', 129));
        Assert.Throws<ArgumentException>(() => new SqlServerOutbox<IdentifierLimitTests>(tooLong));
        Assert.Throws<ArgumentException>(() => new SqlServerInbox<IdentifierLimitTests>(tooLong));
        Assert.Throws<ArgumentException>(() =>
            SqlServerMessagingSchema.CreateOutboxTableSql(tooLong)
        );
        Assert.Throws<ArgumentException>(() =>
            SqlServerMessagingSchema.CreateWorkflowTableSql(tooLong)
        );
        Assert.Contains(
            "CREATE TABLE [billing].[" + new string('t', 128) + "]",
            SqlServerMessagingSchema.CreateInboxTableSql(
                new StorageTable("billing", new string('t', 128))
            ),
            StringComparison.Ordinal
        );
    }
}
