namespace Gloaming.EventSourcing;

/// <summary>One source column that the feed captures into each event's envelope.</summary>
public sealed class EventFeedColumn
{
    /// <summary>Declares a captured column and how its value is rendered.</summary>
    /// <param name="name">The source column, also the envelope member name.</param>
    /// <param name="type">The value's rendering; installation checks it against the column.</param>
    /// <exception cref="ArgumentException">The name is not an identifier the feed accepts: at most
    /// 63 ASCII letters, digits or underscores, starting with a letter or underscore.</exception>
    /// <exception cref="ArgumentOutOfRangeException">The type is not a defined value.</exception>
    public EventFeedColumn(string name, EventFeedColumnType type)
    {
        EventFeedLocation.Identifier(name, nameof(name));
        if (!Enum.IsDefined(type))
            throw new ArgumentOutOfRangeException(nameof(type));

        Name = name;
        Type = type;
    }

    /// <summary>The source column and envelope member name.</summary>
    public string Name { get; }

    /// <summary>How the value is rendered.</summary>
    public EventFeedColumnType Type { get; }
}
