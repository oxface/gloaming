using System.Diagnostics.CodeAnalysis;

namespace Gloaming.Messaging;

/// <summary>
/// The failure-accounting rules every outbox and inbox store applies before it writes a failure.
/// </summary>
/// <remarks>
/// A storage package calls these rules; they never call back into storage. Each store keeps its own
/// locking, fence and accounting statement. These rules do not check whether a code can be stored
/// by the selected provider. Callers must supply codes that the provider can store. A retry delay
/// is nonnegative, and zero makes the message eligible again at once. The same delay rule applies
/// to a role's configured default retry delay.
/// </remarks>
public static class MessagingFailureRules
{
    /// <summary>The maximum failure-code length in UTF-16 code units.</summary>
    public const int MaximumCodeLength = 128;

    /// <summary>Checks a failure code's blankness and length, not its provider storability.</summary>
    /// <param name="code">The candidate code.</param>
    /// <returns>True for a nonblank code of at most <see cref="MaximumCodeLength"/> UTF-16 code
    /// units.</returns>
    public static bool IsCode([NotNullWhen(true)] string? code) =>
        !string.IsNullOrWhiteSpace(code) && code.Length <= MaximumCodeLength;

    /// <summary>Whether a delay is a valid retry delay: nonnegative.</summary>
    /// <param name="delay">The candidate delay.</param>
    /// <returns>True when the delay is zero or positive.</returns>
    public static bool AdmitsRetryDelay(TimeSpan delay) => delay >= TimeSpan.Zero;

    /// <summary>Turns an inbox failure policy's decision into the code and delay a store records.</summary>
    /// <param name="decision">The policy's decision.</param>
    /// <returns>The accounted failure; a null retry delay dead-letters the delivery.</returns>
    /// <exception cref="InvalidOperationException">The decision is null, unknown, has a negative
    /// delay or an invalid code.</exception>
    public static AccountedFailure Normalize(InboxFailureDecision? decision) =>
        decision switch
        {
            InboxFailureDecision.RetryAfter retry => Retry("inbox", retry.Delay, retry.Code),
            InboxFailureDecision.DeadLetter deadLetter => Accept("inbox", deadLetter.Code, null),
            _ => throw InvalidDecision("inbox"),
        };

    /// <summary>Turns an outbox failure policy's decision into the code and delay a store records.</summary>
    /// <param name="decision">The policy's decision.</param>
    /// <returns>The accounted failure; a null retry delay dead-letters the message.</returns>
    /// <exception cref="InvalidOperationException">The decision is null, unknown, has a negative
    /// delay or an invalid code.</exception>
    public static AccountedFailure Normalize(OutboxFailureDecision? decision) =>
        decision switch
        {
            OutboxFailureDecision.RetryAfter retry => Retry("outbox", retry.Delay, retry.Code),
            OutboxFailureDecision.DeadLetter deadLetter => Accept("outbox", deadLetter.Code, null),
            _ => throw InvalidDecision("outbox"),
        };

    private static AccountedFailure Retry(string role, TimeSpan delay, string code) =>
        AdmitsRetryDelay(delay) ? Accept(role, code, delay) : throw InvalidDecision(role);

    private static AccountedFailure Accept(string role, string code, TimeSpan? delay) =>
        IsCode(code)
            ? new(code, delay)
            : throw new InvalidOperationException(
                $"An {role} failure code must be nonblank and at most {MaximumCodeLength} characters."
            );

    private static InvalidOperationException InvalidDecision(string role) =>
        new(
            $"An {role} failure policy must select nonnegative delayed retry or dead-letter state."
        );
}

/// <summary>A normalized failure decision, ready for a store's accounting statement.</summary>
/// <param name="Code">The failure code to retain.</param>
/// <param name="RetryDelay">The nonnegative delay before the message is eligible again, or null to
/// dead-letter it.</param>
public readonly record struct AccountedFailure(string Code, TimeSpan? RetryDelay);
