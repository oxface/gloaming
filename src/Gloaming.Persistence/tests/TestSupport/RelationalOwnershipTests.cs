using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using RelationalOwnershipConsumer;

namespace Gloaming.Persistence.TestSupport;

// The relational value-shape consumers on each database; each database suite derives it once.
public abstract class RelationalOwnershipTests(TestDatabase provider)
{
    // The documents table's columns: values add no table and keep their configured names.
    public static IReadOnlyList<string> ExpectedColumns { get; } =
    [
        "Archived",
        "DefaultsJson",
        "Id",
        "Marker",
        "Name",
        "ReviewComment",
        "ReviewRevision",
        "ReviewSlug",
        "ReviewStatus",
        "ReviewSummary",
        "SelectionRevision",
        "SelectionSlug",
        "SnapshotJson",
        "TechnologyContext",
        "tenant_key",
    ];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeValueShapesRemainCompatibleWithOwnership(bool ownershipFirst) =>
        await ValueShapeJourney.RunAsync(
            provider
                .Use(new DbContextOptionsBuilder(), await provider.CreateDatabaseAsync(Token))
                .Options,
            ownershipFirst,
            Token
        );

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeRelationalValues_PreserveTrackingIsolationAndConcurrency(
        bool registerOwnershipFirst
    )
    {
        var connection = await provider.CreateDatabaseAsync(Token);
        var options = provider.Use(new DbContextOptionsBuilder(), connection).Options;
        await RelationalOwnershipJourney.RunAsync(options, registerOwnershipFirst, Token);
        await using var context = new RelationalDocumentsContext(options, "alpha");
        var entity = Assert.Single(context.Model.GetEntityTypes());
        var table = Assert.Single(context.Model.GetRelationalModel().Tables);
        Assert.Equal("documents", table.Name);
        Assert.Equal("inline_consumer", table.Schema);
        Assert.True(entity.FindProperty(nameof(RelationalDocumentRow.Tenant))!.IsConcurrencyToken);

        await using var native = provider.Connect(connection);
        await native.OpenAsync(Token);
        await using var command = native.CreateCommand();
        // Only fixed identifiers are composed into the statement.
        string sql = $"SELECT * FROM {provider.Table("inline_consumer", "documents")} WHERE 1 = 0";
        command.CommandText = sql;
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.Equal(
            ExpectedColumns.Order(StringComparer.Ordinal),
            Enumerable
                .Range(0, reader.FieldCount)
                .Select(reader.GetName)
                .Order(StringComparer.Ordinal)
        );
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
