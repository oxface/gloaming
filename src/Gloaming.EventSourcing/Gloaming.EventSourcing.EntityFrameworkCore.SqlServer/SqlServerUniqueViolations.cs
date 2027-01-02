using System.Data.Common;
using Microsoft.Data.SqlClient;

namespace Gloaming.EventSourcing.EntityFrameworkCore.SqlServer;

/// <summary>Recognizes SQL Server's unique-key violation.</summary>
/// <remarks>It has no state, so one instance can serve every caller.</remarks>
public sealed class SqlServerUniqueViolations : IUniqueViolationClassifier
{
    /// <inheritdoc/>
    /// <remarks>True for a <see cref="SqlException"/> whose <see cref="SqlException.Number"/> is 2627,
    /// a primary key or unique constraint, or 2601, a unique index. That is the number of the first
    /// error, when the server reported several.</remarks>
    public bool IsUniqueViolation(DbException exception) =>
        exception is SqlException { Number: 2627 or 2601 };
}
