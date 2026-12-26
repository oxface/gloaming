using System.Data.Common;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Recognizes a database's unique-key violation.</summary>
/// <remarks>Npgsql reports one as SQLSTATE 23505, which <see cref="EventStreamConflicts"/>
/// recognizes without a classifier; SqlClient and Microsoft.Data.Sqlite report it only through
/// their own error numbers.</remarks>
/// <example>
/// SQL Server, with a reference to Microsoft.Data.SqlClient:
/// <code>
/// sealed class SqlServerUniqueViolations : IUniqueViolationClassifier
/// {
///     public bool IsUniqueViolation(DbException exception) =>
///         exception is SqlException { Number: 2627 or 2601 };
/// }
/// </code>
/// </example>
public interface IUniqueViolationClassifier
{
    /// <summary>Returns whether the database refused a write because a unique key already
    /// exists.</summary>
    /// <param name="exception">The driver's exception.</param>
    /// <returns>True for a unique violation.</returns>
    bool IsUniqueViolation(DbException exception);
}
