using System.Data.Common;

namespace Gloaming.EventSourcing.EntityFrameworkCore;

/// <summary>Recognizes a database's unique-key violation.</summary>
/// <remarks>Npgsql reports one as SQLSTATE 23505, which <see cref="EventStreamConflicts"/>
/// recognizes without a classifier; SqlClient and Microsoft.Data.Sqlite report it only through
/// their own error numbers. For SQL Server, the package
/// <c>Gloaming.EventSourcing.EntityFrameworkCore.SqlServer</c> has the classifier
/// <c>SqlServerUniqueViolations</c>. SQLite needs none: its single writer prevents the race.</remarks>
public interface IUniqueViolationClassifier
{
    /// <summary>Returns whether the database refused a write because a unique key already
    /// exists.</summary>
    /// <param name="exception">The driver's exception.</param>
    /// <returns>True for a unique violation.</returns>
    bool IsUniqueViolation(DbException exception);
}
