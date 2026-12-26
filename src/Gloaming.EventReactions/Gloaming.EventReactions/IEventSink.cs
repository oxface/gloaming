namespace Gloaming.EventReactions;

/// <summary>Captures ordinary event objects for later explicit reaction dispatch.</summary>
public interface IEventSink
{
    /// <summary>Records one nonnull occurrence in capture order without executing reactions.</summary>
    void Raise(object fact);
}
