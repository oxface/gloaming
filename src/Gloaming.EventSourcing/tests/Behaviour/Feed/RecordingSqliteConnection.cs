using Microsoft.Data.Sqlite;

namespace Gloaming.EventSourcing.FeedBehaviour;

// Keeps every command the connection creates, the driver's own BEGIN and COMMIT included.
public sealed class RecordingSqliteConnection(string connectionString)
    : SqliteConnection(connectionString)
{
    private readonly List<SqliteCommand> _commands = [];

    public IReadOnlyList<SqliteCommand> Commands => _commands;

    public override SqliteCommand CreateCommand()
    {
        var command = base.CreateCommand();
        _commands.Add(command);
        return command;
    }
}
