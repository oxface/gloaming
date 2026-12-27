using System.Data.Common;
using System.Text;
using Npgsql;

namespace Gloaming.Tenancy.EntityFrameworkCore.Postgres;

// The package's one way to build SQL commands and quote identifiers, after ADR 0050's ADO.NET
// convention. No command sets CommandTimeout, so each inherits the connection string's Command
// Timeout, whatever timeout EF is given.
internal static class RlsCommands
{
    internal static DbCommand Command(
        string sql,
        DbConnection connection,
        DbTransaction? transaction = null
    )
    {
        var command = connection.CreateCommand();
        command.CommandText = sql;
        command.Transaction = transaction;
        return command;
    }

    // Sets no DbType, so that Npgsql takes the type from the value: text for a string, text[] for
    // an array of strings, boolean for a bool and bigint for a long.
    internal static void Parameter(DbCommand command, string name, object value)
    {
        var parameter = command.CreateParameter();
        parameter.ParameterName = name;
        parameter.Value = value;
        command.Parameters.Add(parameter);
    }

    // Npgsql's quoting: always double quotes, with embedded double quotes doubled. The base types
    // quote nothing without a driver's builder.
    internal static string Quote(string identifier)
    {
        using var identifiers = new NpgsqlCommandBuilder();
        return identifiers.QuoteIdentifier(identifier);
    }

    // PostgreSQL silently truncates a longer identifier, so two long names could name one table.
    // It applies to the names a model declares; a name read from the catalog already exists.
    internal static void Identifier(string identifier, string use, string paramName)
    {
        if (Encoding.UTF8.GetByteCount(identifier) > TenantRlsMetadata.MaxIdentifierBytes)
            throw new ArgumentException(
                $"Use PostgreSQL identifiers of at most {TenantRlsMetadata.MaxIdentifierBytes} UTF-8 bytes. The {use} is '{identifier}'.",
                paramName
            );
    }

    // How PostgreSQL names an identifier in a message: bare when it needs no quotes, otherwise
    // quoted as above.
    internal static string Name(string identifier) =>
        identifier.Length > 0
        && (char.IsAsciiLetterLower(identifier[0]) || identifier[0] == '_')
        && identifier.All(character =>
            char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character == '_'
        )
            ? identifier
            : Quote(identifier);
}
