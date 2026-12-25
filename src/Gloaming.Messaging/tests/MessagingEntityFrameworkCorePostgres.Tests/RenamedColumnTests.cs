using Gloaming.Samples.Messaging.Exports;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;

namespace Gloaming.Messaging.EntityFrameworkCorePostgres.Tests;

// An application's snapshot of today, which `dotnet ef` wrote for the Exports sample, against the
// mapping of a later release. The release renames two columns of one type: without their property
// names EF pairs them by type, in the wrong order, and each column gets the other's data.
public sealed class RenamedColumnTests
{
    [Fact]
    public void Columns_RenamedUnderTheirPropertyNames_AreEachRenamedInPlaceByTheNextMigration()
    {
        var options = new DbContextOptionsBuilder<ExportDbContext>();
        ExportDbContext.Configure(options, "Host=not-opened");
        options.ReplaceService<IModelCustomizer, LaterRelease>();
        using var context = new ExportDbContext(options.Options);
        var snapshot = (IMutableModel)
            context.GetService<IMigrationsAssembly>().ModelSnapshot!.Model;
        var today = context
            .GetService<IModelRuntimeInitializer>()
            .Initialize(snapshot.FinalizeModel(), designTime: true, validationLogger: null);

        var operations = context
            .GetService<IMigrationsModelDiffer>()
            .GetDifferences(
                today.GetRelationalModel(),
                context.GetService<IDesignTimeModel>().Model.GetRelationalModel()
            );

        Assert.Equal(
            [("causation_id", "source_id"), ("correlation_id", "conversation_id")],
            operations
                .Select(Assert.IsType<RenameColumnOperation>)
                .Select(rename => (rename.Name, rename.NewName))
                .Order()
        );
    }

    private sealed class LaterRelease(ModelCustomizerDependencies dependencies)
        : RelationalModelCustomizer(dependencies)
    {
        public override void Customize(ModelBuilder modelBuilder, DbContext context)
        {
            base.Customize(modelBuilder, context);
            var outbox = modelBuilder.Entity($"Gloaming.Outbox:{ExportDbContext.Outbox}");
            outbox.Property("CausationId").HasColumnName("source_id");
            outbox.Property("CorrelationId").HasColumnName("conversation_id");
        }
    }
}
