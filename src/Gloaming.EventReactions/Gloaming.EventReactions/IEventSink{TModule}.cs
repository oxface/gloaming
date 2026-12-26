namespace Gloaming.EventReactions;

/// <summary>The event sink of one consumer module.</summary>
/// <typeparam name="TModule">The type that names the consumer's module.</typeparam>
public interface IEventSink<TModule> : IEventSink { }
