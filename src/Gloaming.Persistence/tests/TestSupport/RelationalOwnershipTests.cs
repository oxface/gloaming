using Gloaming.Persistence.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using RelationalOwnershipConsumer;

namespace Gloaming.Persistence.TestSupport;

// The relational value-shape consumers on each database; each database suite derives it once.
// Every case runs for both registration orders (ownership before or after the complex values).
// Automatic change detection is off, so each save first detects the consumer's edits itself.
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
    public async Task OwnedDocuments_WithValuesAndNamedFilters_KeepTheirColumnsAndComposeFilters(
        bool ownershipFirst
    )
    {
        var (connection, documents) = await SeedDocumentsAsync(ownershipFirst);
        await using (var context = documents("alpha"))
        {
            context.Add(
                new RelationalDocumentRow
                {
                    Id = Guid.NewGuid(),
                    Tenant = "alpha",
                    Archived = true,
                }
            );
            await SaveAsync(context, asynchronous: true);
            Assert.Equal(1, await context.Documents.CountAsync(Token));
            Assert.Equal(
                2,
                await context.Documents.IgnoreQueryFilters(["Archived"]).CountAsync(Token)
            );

            var entity = Assert.Single(context.Model.GetEntityTypes());
            var table = Assert.Single(context.Model.GetRelationalModel().Tables);
            Assert.Equal(("documents", "inline_consumer"), (table.Name, table.Schema));
            Assert.True(
                entity.FindProperty(nameof(RelationalDocumentRow.Tenant))!.IsConcurrencyToken
            );
        }

        await using var native = provider.Connect(connection);
        await native.OpenAsync(Token);
        await using var command = native.CreateCommand();
        // Only fixed identifiers are composed into the statement.
        command.CommandText =
            $"SELECT * FROM {provider.Table("inline_consumer", "documents")} WHERE 1 = 0";
        await using var reader = await command.ExecuteReaderAsync(Token);
        Assert.Equal(
            ExpectedColumns.Order(StringComparer.Ordinal),
            Enumerable
                .Range(0, reader.FieldCount)
                .Select(reader.GetName)
                .Order(StringComparer.Ordinal)
        );
    }

    // Each save changes one shape: a scalar record, a leaf two complex levels down, optional
    // values (absent, present, replaced, removed), a nullable leaf, and JSON beside them. A
    // rolled-back nested edit leaves the stored row as it was.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InlineAndJsonValueEdits_OnTheOwnedRow_RoundTrip(
        bool ownershipFirst,
        bool asynchronous
    )
    {
        var (_, documents) = await SeedDocumentsAsync(ownershipFirst);
        Guid id;
        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            id = row.Id;
            Assert.Null(row.Text.TechnologyContext);
            row.Text = new("Edited", "PostgreSQL");
            await SaveAsync(context, asynchronous);
        }

        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            Assert.Equal(new TextValue("Edited", "PostgreSQL"), row.Text);
            row.Review.Notes.Summary = "Nested edit";
            await SaveAsync(context, asynchronous);
        }

        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            Assert.Equal("Nested edit", row.Review.Notes.Summary);
            Assert.Null(row.Selection);
            Assert.Null(row.Review.SelectedType);
            row.Selection = new("selected", 2);
            row.Review.SelectedType = new("reviewed", 3);
            await SaveAsync(context, asynchronous);
        }

        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            Assert.Equal(new SelectionValue("selected", 2), row.Selection);
            Assert.Equal(new SelectionValue("reviewed", 3), row.Review.SelectedType);
            row.Selection = row.Selection! with { Revision = 4 };
            row.Review.SelectedType = row.Review.SelectedType! with { Revision = 5 };
            await SaveAsync(context, asynchronous);
        }

        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            Assert.Equal((4, 5), (row.Selection?.Revision, row.Review.SelectedType?.Revision));
            row.Selection = null;
            row.Review.SelectedType = null;
            row.Text = row.Text with { TechnologyContext = null };
            row.Snapshot = new("Edited JSON");
            row.Defaults[0] = new("basic", "Edited default");
            await SaveAsync(context, asynchronous);
        }

        // A JSON-only save on the mixed entity passes the same owner guard.
        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            Assert.Equal("Edited JSON", row.Snapshot.Label);
            Assert.Equal(new ScaleValue("basic", "Edited default"), Assert.Single(row.Defaults));
            row.Snapshot = new("JSON only");
            await SaveAsync(context, asynchronous);
        }

        await using (var context = documents("alpha"))
        {
            await using var transaction = await context.Database.BeginTransactionAsync(Token);
            var row = await context.Documents.SingleAsync(Token);
            row.Review.Notes.Summary = "Rolled back";
            await SaveAsync(context, asynchronous);
            await transaction.RollbackAsync(Token);
        }

        await using var fresh = documents("alpha");
        var saved = await fresh.Documents.SingleAsync(Token);
        Assert.Equal((id, "unchanged scalar"), (saved.Id, saved.Marker));
        Assert.Equal(new TextValue("Edited", null), saved.Text);
        Assert.Null(saved.Selection);
        Assert.Null(saved.Review.SelectedType);
        Assert.Equal("Nested edit", saved.Review.Notes.Summary);
        Assert.Equal("JSON only", saved.Snapshot.Label);
    }

    // A foreign insert, an attached foreign edit or delete, a loaded foreign nested edit and a
    // changed owner fail the tenant guard. A detached row that claims the current tenant passes
    // it, and the stored-owner concurrency predicate refuses the write instead. The owner's own
    // detached delete is an ordinary native delete.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ForeignOrForgedInlineWrite_AgainstAnotherTenantsRow_IsRejectedAndLeavesItUnchanged(
        bool ownershipFirst,
        bool asynchronous
    )
    {
        var (_, documents) = await SeedDocumentsAsync(ownershipFirst);
        Guid betaId;
        await using (var beta = documents("beta"))
            betaId = (await beta.Documents.SingleAsync(Token)).Id;

        await using (var context = documents("alpha"))
        {
            context.Add(new RelationalDocumentRow { Id = Guid.NewGuid(), Tenant = "beta" });
            await AssertGuardedAsync(context, asynchronous, TenantOwnershipFailure.ForeignOwner);
        }

        foreach (var deleting in new[] { false, true })
        {
            await using (var context = documents("alpha"))
            {
                var foreign = new RelationalDocumentRow { Id = betaId, Tenant = "beta" };
                context.Attach(foreign);
                if (deleting)
                    context.Remove(foreign);
                else
                    foreign.Review.Notes.Summary = "Foreign nested edit";

                await AssertGuardedAsync(
                    context,
                    asynchronous,
                    TenantOwnershipFailure.ForeignOwner
                );
            }

            await using (var context = documents("alpha"))
            {
                var forged = new RelationalDocumentRow { Id = betaId, Tenant = "alpha" };
                context.Attach(forged);
                if (deleting)
                    context.Remove(forged);
                else
                    forged.Review.Notes.Summary = "Forged nested edit";

                await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                    SaveAsync(context, asynchronous)
                );
            }
        }

        await using (var context = documents("alpha"))
        {
            var foreign = await context
                .Documents.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == betaId, Token);
            foreign.Review.Notes.Comment = "Foreign tracked edit";
            await AssertGuardedAsync(context, asynchronous, TenantOwnershipFailure.ForeignOwner);
        }

        await using (var context = documents("alpha"))
        {
            var row = await context.Documents.SingleAsync(Token);
            row.Tenant = "beta";
            row.Review.Notes.Comment = "Changed owner";
            await AssertGuardedAsync(
                context,
                asynchronous,
                TenantOwnershipFailure.OwnershipChanged
            );
        }

        await using (var fresh = documents("beta"))
        {
            var saved = await fresh.Documents.SingleAsync(Token);
            Assert.Equal(betaId, saved.Id);
            Assert.Equal("Original", saved.Text.Name);
            Assert.Equal("Original summary", saved.Review.Notes.Summary);
            Assert.Null(saved.Review.Notes.Comment);
        }

        var deleteId = Guid.NewGuid();
        await using (var context = documents("alpha"))
        {
            context.Add(new RelationalDocumentRow { Id = deleteId, Tenant = "alpha" });
            await SaveAsync(context, asynchronous);
        }

        await using (var context = documents("alpha"))
        {
            context.Remove(new RelationalDocumentRow { Id = deleteId, Tenant = "alpha" });
            await SaveAsync(context, asynchronous);
        }

        await using var afterDelete = documents("alpha");
        Assert.False(await afterDelete.Documents.AnyAsync(row => row.Id == deleteId, Token));
    }

    // Ownership adds no column, constraint or index: the DDL matches a context that maps the
    // same values with a plain query filter instead.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeValueStorage_WithOwnershipRegistered_IsUnchanged(bool ownershipFirst)
    {
        var options = provider
            .Use(new DbContextOptionsBuilder(), await provider.CreateDatabaseAsync(Token))
            .Options;
        await using var native = new NativeValueShapesContext(options, "alpha");
        await using var guarded = ValueShapes(options, ownershipFirst, "alpha");
        Assert.Equal(
            native.Database.GenerateCreateScript(),
            guarded.Database.GenerateCreateScript()
        );
    }

    // Record structs, optional values with a discriminator, root and inline primitive
    // collections, a converted leaf and a root JSON array: replacement, in-place mutation and
    // optional removal each round-trip under ownership.
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ValueShapeEdits_OnTheOwnedRow_RoundTrip(
        bool ownershipFirst,
        bool asynchronous
    )
    {
        var (_, rows) = await SeedValueShapesAsync(ownershipFirst);
        await using (var context = rows("alpha"))
        {
            var row = await context.Rows.SingleAsync(Token);
            row.Position = new(3, 4);
            row.OptionalPosition = new(5, 6);
            row.OptionalData = new() { Text = null };
            row.RootArray[0] = "Edited";
            row.RootList.Add("Added");
            row.Data.Numbers[0]++;
            row.Data.Names[0] = "Edited";
            row.Data.Code = new("Edited");
            row.JsonArray[0] = "Edited";
            await SaveAsync(context, asynchronous);
        }

        await using (var context = rows("alpha"))
        {
            var row = await context.Rows.SingleAsync(Token);
            Assert.Equal(new Coordinate(3, 4), row.Position);
            Assert.Equal(new Coordinate(5, 6), row.OptionalPosition);
            Assert.NotNull(row.OptionalData);
            Assert.Null(row.OptionalData.Text);
            Assert.Equal(["Edited"], row.RootArray);
            Assert.Equal(["Original", "Added"], row.RootList);
            Assert.Equal([2], row.Data.Numbers);
            Assert.Equal(["Edited"], row.Data.Names);
            Assert.Equal(new ReferenceCode("Edited"), row.Data.Code);
            Assert.Equal(["Edited"], row.JsonArray);
            row.OptionalPosition = null;
            row.OptionalData = null;
            await SaveAsync(context, asynchronous);
        }

        await using (var context = rows("alpha"))
        {
            var row = await context.Rows.SingleAsync(Token);
            Assert.Null(row.OptionalPosition);
            Assert.Null(row.OptionalData);
            row.Data.Numbers[0]++;
            await SaveAsync(context, asynchronous);
        }

        // The last save changed only an element of an inline primitive collection.
        await using var fresh = rows("alpha");
        var saved = await fresh.Rows.SingleAsync(Token);
        Assert.Equal([3], saved.Data.Numbers);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ForeignOrForgedPrimitiveCollectionEdit_AgainstAnotherTenantsRow_IsRejected(
        bool ownershipFirst,
        bool asynchronous
    )
    {
        var (betaId, rows) = await SeedValueShapesAsync(ownershipFirst);
        await using (var context = rows("alpha"))
        {
            var foreign = await context
                .Rows.IgnoreQueryFilters()
                .SingleAsync(row => row.Id == betaId, Token);
            foreign.Data.Numbers[0] = 100;
            var failure = await Assert.ThrowsAsync<TenantOwnershipException>(() =>
                SaveAsync(context, asynchronous)
            );
            Assert.Equal(TenantOwnershipFailure.ForeignOwner, failure.Reason);
        }

        await using (var context = rows("alpha"))
        {
            var forged = new ValueShapesRow { Id = betaId, Tenant = "alpha" };
            context.Attach(forged);
            forged.RootArray[0] = "Forged";
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
                SaveAsync(context, asynchronous)
            );
        }

        await using var fresh = rows("beta");
        var saved = await fresh.Rows.SingleAsync(Token);
        Assert.Equal(["Original"], saved.RootArray);
        Assert.Equal([1], saved.Data.Numbers);
    }

    private async Task<(
        string Connection,
        Func<string, RelationalDocumentsContext> Documents
    )> SeedDocumentsAsync(bool ownershipFirst)
    {
        var connection = await provider.CreateDatabaseAsync(Token);
        var options = provider.Use(new DbContextOptionsBuilder(), connection).Options;
        RelationalDocumentsContext Open(string tenant)
        {
            RelationalDocumentsContext context = ownershipFirst
                ? new EarlyOwnershipContext(options, tenant)
                : new RelationalDocumentsContext(options, tenant);
            context.ChangeTracker.AutoDetectChangesEnabled = false;
            return context;
        }

        foreach (var tenant in new[] { "alpha", "beta" })
        {
            await using var context = Open(tenant);
            await context.Database.EnsureCreatedAsync(Token);
            context.Add(
                new RelationalDocumentRow
                {
                    Id = Guid.NewGuid(),
                    Tenant = tenant,
                    Defaults = [new("basic", "Basic")],
                }
            );
            await SaveAsync(context, asynchronous: true);
        }

        return (connection, Open);
    }

    // The native context, without ownership, creates the table and seeds one row per tenant.
    private async Task<(Guid BetaId, Func<string, ValueShapesContext> Rows)> SeedValueShapesAsync(
        bool ownershipFirst
    )
    {
        var options = provider
            .Use(new DbContextOptionsBuilder(), await provider.CreateDatabaseAsync(Token))
            .Options;
        var betaId = Guid.NewGuid();
        await using (var native = new NativeValueShapesContext(options, "alpha"))
        {
            await native.Database.EnsureCreatedAsync(Token);
            native.AddRange(
                new ValueShapesRow { Id = Guid.NewGuid(), Tenant = "alpha" },
                new ValueShapesRow { Id = betaId, Tenant = "beta" }
            );
            await native.SaveChangesAsync(Token);
        }

        return (betaId, tenant => ValueShapes(options, ownershipFirst, tenant));
    }

    private static ValueShapesContext ValueShapes(
        DbContextOptions options,
        bool ownershipFirst,
        string tenant
    )
    {
        ValueShapesContext context = ownershipFirst
            ? new EarlyValueShapesContext(options, tenant)
            : new ValueShapesContext(options, tenant);
        context.ChangeTracker.AutoDetectChangesEnabled = false;
        return context;
    }

    // Automatic detection is off, so the consumer detects its edits before each save.
    private static async Task SaveAsync(DbContext context, bool asynchronous)
    {
        context.ChangeTracker.DetectChanges();
        if (asynchronous)
            await context.SaveChangesAsync(Token);
        else
            context.SaveChanges();
    }

    private static async Task AssertGuardedAsync(
        DbContext context,
        bool asynchronous,
        TenantOwnershipFailure reason
    )
    {
        var failure = await Assert.ThrowsAsync<TenantOwnershipException>(() =>
            SaveAsync(context, asynchronous)
        );
        Assert.Equal(reason, failure.Reason);
    }

    private static CancellationToken Token => TestContext.Current.CancellationToken;
}
