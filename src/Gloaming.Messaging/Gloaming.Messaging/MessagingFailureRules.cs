using System.Diagnostics.CodeAnalysis;
using Gloaming.Json;

namespace Gloaming.Messaging;

/// <summary>
/// The failure-code and retry-delay rules that failure policies and recorded failures follow.
/// </summary>
/// <remarks>
/// <see cref="OutboxDispatcher{TStore}"/> and <see cref="InboxProcessor{TStore}"/> apply them to a
/// policy's decision before a store writes it, and every store applies <see cref="AdmitCode"/> to
/// a dead-letter code filter. A code that passes <see cref="AdmitCode"/> can be stored and
/// compared on every supported database. A retry delay is nonnegative, and zero makes the message
/// eligible again at once. The same delay rule applies to a role's configured default retry delay.
/// </remarks>
public static class MessagingFailureRules
{
    /// <summary>The maximum failure-code length in UTF-16 code units.</summary>
    public const int MaximumCodeLength = 128;

    /// <summary>Checks a failure code before a store records it or filters dead letters by it.</summary>
    /// <param name="code">The candidate code.</param>
    /// <param name="paramName">The caller's parameter name, reported as
    /// <see cref="ArgumentException.ParamName"/>.</param>
    /// <remarks>
    /// A code is nonblank text of at most <see cref="MaximumCodeLength"/> UTF-16 code units that
    /// follows the text rule of <see cref="MessagingStorageRules.AdmitKey"/>: no NUL, no unpaired
    /// surrogate and no trailing space. Such a code reads back and filters the same on every
    /// database.
    /// </remarks>
    /// <exception cref="ArgumentNullException"><paramref name="code"/> is null.</exception>
    /// <exception cref="ArgumentException"><paramref name="code"/> is blank, longer than
    /// <see cref="MaximumCodeLength"/>, contains NUL or an unpaired surrogate, or ends in a
    /// space.</exception>
    public static void AdmitCode([NotNull] string? code, string paramName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(code, paramName);
        if (code.Length > MaximumCodeLength)
            throw new ArgumentException(
                $"A failure code holds at most {MaximumCodeLength} UTF-16 code units.",
                paramName
            );

        TextAdmission.Admit(code, paramName);
        MessagingStorageRules.RefuseTrailingSpace(code, paramName);
    }

    /// <summary>Whether a delay is a valid retry delay: nonnegative.</summary>
    /// <param name="delay">The candidate delay.</param>
    /// <returns>True when the delay is zero or positive.</returns>
    public static bool AdmitsRetryDelay(TimeSpan delay) => delay >= TimeSpan.Zero;

    // Turns a policy's decision into the code and delay a store records; a null retry delay
    // dead-letters. A null or unknown decision, a negative delay or an invalid code throws
    // InvalidOperationException.
    internal static AccountedFailure Normalize(FailureDecision? decision)
    {
        AccountedFailure accounted = decision switch
        {
            FailureDecision.RetryAfter retry when AdmitsRetryDelay(retry.Delay) => new(
                retry.Code,
                retry.Delay
            ),
            FailureDecision.DeadLetter deadLetter => new(deadLetter.Code, null),
            _ => throw new InvalidOperationException(
                "A failure policy must select nonnegative delayed retry or dead-letter state."
            ),
        };
        try
        {
            AdmitCode(accounted.Code, nameof(decision));
        }
        catch (ArgumentException failure)
        {
            throw new InvalidOperationException(
                $"A failure code must be nonblank and at most {MaximumCodeLength} characters.",
                failure
            );
        }

        return accounted;
    }
}

/// <summary>A normalized failure decision, ready for a store's accounting statement.</summary>
/// <param name="Code">The failure code to retain.</param>
/// <param name="RetryDelay">The nonnegative delay before the message is eligible again, or null to
/// dead-letter it.</param>
public readonly record struct AccountedFailure(string Code, TimeSpan? RetryDelay);
