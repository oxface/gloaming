using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Gloaming.EntityFrameworkCore.Sqlite;

/// <summary>Lets the application's migrations create the tables that Gloaming's SQLite mapping
/// packages map as <c>STRICT</c> tables.</summary>
public static class SqliteStrictTablesDbContextOptionsBuilderExtensions
{
    /// <summary>Replaces EF's migrations SQL generator with one that adds <c>STRICT</c> to the
    /// tables that Gloaming's SQLite mapping packages map.</summary>
    /// <remarks>
    /// <para>
    /// Call it after <c>UseSqlite</c>, wherever the application builds the options of a context
    /// that maps such tables, a design-time factory included. One call serves the tables of every
    /// mapping package that the context uses. It changes only the SQL of a mapped
    /// table's <c>CREATE TABLE</c>, also when EF rebuilds the table. The application's own tables
    /// and the migration files stay the same. A repeated call has no further effect.
    /// </para>
    /// <para>
    /// Without this call the mapping methods throw while EF builds the model, also in a context
    /// that never migrates.
    /// </para>
    /// <para>
    /// The call is EF's <c>ReplaceService</c> for <see cref="IMigrationsSqlGenerator"/>. If the
    /// application replaces that service too, the last call wins and the other one is silently
    /// lost: with the application's generator last, the tables are not <c>STRICT</c> unless that
    /// generator adds the word. EF refuses it on options with an internal service provider of the
    /// application's own.
    /// </para>
    /// </remarks>
    /// <param name="options">The options of the context whose migrations own the tables.</param>
    /// <returns>The same options builder, for chaining.</returns>
    public static DbContextOptionsBuilder UseSqliteStrictTables(
        this DbContextOptionsBuilder options
    )
    {
        ArgumentNullException.ThrowIfNull(options);

        ((IDbContextOptionsBuilderInfrastructure)options).AddOrUpdateExtension(
            new StrictTablesOptionsExtension()
        );
        return options.ReplaceService<IMigrationsSqlGenerator, StrictTablesSqlGenerator>();
    }

    /// <summary>Replaces EF's migrations SQL generator with one that adds <c>STRICT</c> to the
    /// tables that Gloaming's SQLite mapping packages map.</summary>
    /// <remarks>As <see cref="UseSqliteStrictTables(DbContextOptionsBuilder)"/>, for typed
    /// options.</remarks>
    /// <typeparam name="TContext">The context whose migrations own the tables.</typeparam>
    /// <param name="options">The options of that context.</param>
    /// <returns>The same options builder, for chaining.</returns>
    public static DbContextOptionsBuilder<TContext> UseSqliteStrictTables<TContext>(
        this DbContextOptionsBuilder<TContext> options
    )
        where TContext : DbContext
    {
        ((DbContextOptionsBuilder)options).UseSqliteStrictTables();
        return options;
    }
}
