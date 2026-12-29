using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.EntityFrameworkCore.Sqlite.CapabilityAuthoring;

/// <summary>Marks a table that a mapping package adds to the application's model as a
/// <c>STRICT</c> one.</summary>
public static class SqliteStrictTableEntityTypeBuilderExtensions
{
    /// <summary>Lets the application's migrations create and rebuild the entity's table as a
    /// <c>STRICT</c> one.</summary>
    /// <remarks>The mark is the annotation <c>Gloaming:SqliteStrict</c> on the entity. The
    /// application's migrations store it, and
    /// <see cref="SqliteStrictTablesDbContextOptionsBuilderExtensions.UseSqliteStrictTables(DbContextOptionsBuilder)"/>
    /// brings the SQL generator that reads it.</remarks>
    /// <param name="row">The entity, while the application configures its model.</param>
    /// <returns>The same entity builder, for chaining.</returns>
    /// <exception cref="InvalidOperationException">The options of the context lack
    /// <c>UseSqliteStrictTables</c>.</exception>
    public static EntityTypeBuilder HasSqliteStrictTable(this EntityTypeBuilder row)
    {
        ArgumentNullException.ThrowIfNull(row);

        StrictTablesCall.Require(row.Metadata.Model);

        return row.HasAnnotation(StrictTablesSqlGenerator.StrictAnnotation, true);
    }
}
