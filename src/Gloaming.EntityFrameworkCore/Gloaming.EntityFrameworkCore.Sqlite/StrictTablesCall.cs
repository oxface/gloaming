using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Metadata.Conventions;
using Microsoft.EntityFrameworkCore.Metadata.Conventions.Infrastructure;

namespace Gloaming.EntityFrameworkCore.Sqlite;

// Shows a mapping package that the context's options have UseSqliteStrictTables. EF runs the first
// convention before OnModelCreating and the second after it, so the mark exists only while the
// application configures its model and reaches no migration.
internal sealed class StrictTablesCall
    : IConventionSetPlugin,
        IModelInitializedConvention,
        IModelFinalizingConvention
{
    private const string Mark = "Gloaming:SqliteStrictTablesCall";

    internal static void Require(IReadOnlyModel model)
    {
        if (model.FindAnnotation(Mark) is null)
            throw new InvalidOperationException(
                "Call UseSqliteStrictTables() after UseSqlite(...) wherever the options of this "
                    + "context are built, an IDesignTimeDbContextFactory included. Without it, EF "
                    + "migrations create the tables that Gloaming maps without STRICT."
            );
    }

    public ConventionSet ModifyConventions(ConventionSet conventionSet)
    {
        conventionSet.Add(this);
        return conventionSet;
    }

    public void ProcessModelInitialized(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context
    ) => modelBuilder.HasAnnotation(Mark, true);

    public void ProcessModelFinalizing(
        IConventionModelBuilder modelBuilder,
        IConventionContext<IConventionModelBuilder> context
    ) => modelBuilder.HasNoAnnotation(Mark);
}
