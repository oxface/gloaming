namespace Gloaming.Messaging;

/// <summary>What one planning call wrote; provisional until the caller commits.</summary>
/// <param name="Staged">Finite occurrences staged by this call, including any newly armed future occurrence.</param>
/// <param name="Examined">Forward elapsed-candidate steps taken by this call, at most <c>maximumExamined</c>.</param>
/// <param name="MoreWork">Whether another bounded call has work left; it promises no fairness or delay.</param>
public sealed record RecurrencePlan(int Staged, int Examined, bool MoreWork);
