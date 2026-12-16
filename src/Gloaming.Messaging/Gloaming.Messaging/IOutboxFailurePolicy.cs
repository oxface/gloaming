namespace Gloaming.Messaging;

/// <summary>Consumer classification and retry/stop policy for one module's outgoing work.</summary>
/// <remarks>Decide synchronously without I/O or business mutation. Exceptions do not prove transport rejection.</remarks>
/// <typeparam name="TStore">The key naming the module's outbox registration.</typeparam>
public interface IOutboxFailurePolicy<TStore>
{
    /// <summary>Select eligibility after a publisher exception while its claim remains valid.</summary>
    /// <param name="failure">The failed publication and its proposed counts.</param>
    /// <returns>The decision to record.</returns>
    OutboxFailureDecision Decide(OutboxFailure failure);
}
