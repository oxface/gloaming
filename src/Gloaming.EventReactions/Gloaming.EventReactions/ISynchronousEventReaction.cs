namespace Gloaming.EventReactions;

/// <summary>A reaction that also supports native synchronous saving without blocking on asynchronous work.</summary>
public interface ISynchronousEventReaction<in TEvent>
    where TEvent : notnull
{
    /// <summary>Handles one occurrence synchronously within the owning native operation.</summary>
    void Handle(TEvent fact);
}
