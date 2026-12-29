using System.Data.Common;

namespace Gloaming.AdoNet.StorageAuthoring;

// The calls to a driver that the two translators and the row reader make. Each starts in an async
// method, so an exception that an override throws before it returns its task is in the task.
internal static class DriverCalls
{
    internal static async Task<int> ExecuteNonQueryAsync(
        DbCommand command,
        CancellationToken cancellationToken
    ) => await command.ExecuteNonQueryAsync(cancellationToken);

    internal static async Task<object?> ExecuteScalarAsync(
        DbCommand command,
        CancellationToken cancellationToken
    ) => await command.ExecuteScalarAsync(cancellationToken);

    internal static async Task<DbDataReader> ExecuteReaderAsync(
        DbCommand command,
        CancellationToken cancellationToken
    ) => await command.ExecuteReaderAsync(cancellationToken);

    internal static async Task<bool> ReadAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    ) => await reader.ReadAsync(cancellationToken);

    internal static async Task<bool> NextResultAsync(
        DbDataReader reader,
        CancellationToken cancellationToken
    ) => await reader.NextResultAsync(cancellationToken);

    internal static async Task DisposeAsync(DbDataReader reader) => await reader.DisposeAsync();
}
