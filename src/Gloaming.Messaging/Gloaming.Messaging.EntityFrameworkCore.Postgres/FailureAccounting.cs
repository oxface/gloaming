using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Which retry delays a role admits. Each rule is the role's published contract:
// InboxFailureDecision.RetryAfter and InboxProcessingOptions.RetryDelay require a positive
// delay, while OutboxFailureDecision.RetryAfter and OutboxDispatchOptions.RetryDelay also
// admit zero, which makes the message claimable again at once.
internal enum RetryDelayRule
{
    Positive = 1,
    Nonnegative = 2,
}

// Failure accounting shared by the inbox and outbox. It turns a consumer decision into the
// stored code and retry delay, enforcing the code rule and the role's retry-delay rule
// before any accounting write. Each role keeps its own locking, fence and UPDATE.
internal static class FailureAccounting
{
    // Matches the varchar(128) last_failure_code column of both fixed tables.
    internal const int MaximumCodeLength = 128;

    private static readonly Role Inbox = new("inbox", RetryDelayRule.Positive);
    private static readonly Role Outbox = new("outbox", RetryDelayRule.Nonnegative);

    internal static AccountedFailure Normalize(InboxFailureDecision? decision) =>
        decision switch
        {
            InboxFailureDecision.RetryAfter retry => Inbox.Retry(retry.Delay, retry.Code),
            InboxFailureDecision.DeadLetter deadLetter => Inbox.DeadLetter(deadLetter.Code),
            _ => throw Inbox.InvalidDecision(),
        };

    internal static AccountedFailure Normalize(OutboxFailureDecision? decision) =>
        decision switch
        {
            OutboxFailureDecision.RetryAfter retry => Outbox.Retry(retry.Delay, retry.Code),
            OutboxFailureDecision.DeadLetter deadLetter => Outbox.DeadLetter(deadLetter.Code),
            _ => throw Outbox.InvalidDecision(),
        };

    // Registration applies the same rules to the configured default retry delays.
    internal static bool AdmitsInboxRetryDelay(TimeSpan delay) => Admits(Inbox.DelayRule, delay);

    internal static bool AdmitsOutboxRetryDelay(TimeSpan delay) => Admits(Outbox.DelayRule, delay);

    internal static bool IsCode([NotNullWhen(true)] string? code) =>
        !string.IsNullOrWhiteSpace(code) && code.Length <= MaximumCodeLength;

    private static bool Admits(RetryDelayRule rule, TimeSpan delay) =>
        rule switch
        {
            RetryDelayRule.Positive => delay > TimeSpan.Zero,
            RetryDelayRule.Nonnegative => delay >= TimeSpan.Zero,
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };

    private static string Describe(RetryDelayRule rule) =>
        rule switch
        {
            RetryDelayRule.Positive => "positive",
            RetryDelayRule.Nonnegative => "nonnegative",
            _ => throw new ArgumentOutOfRangeException(nameof(rule)),
        };

    private sealed record Role(string Name, RetryDelayRule DelayRule)
    {
        internal AccountedFailure Retry(TimeSpan delay, string code) =>
            Admits(DelayRule, delay) ? Accept(code, delay) : throw InvalidDecision();

        internal AccountedFailure DeadLetter(string code) => Accept(code, null);

        internal InvalidOperationException InvalidDecision() =>
            new(
                $"An {Name} failure policy must select {Describe(DelayRule)} delayed retry or dead-letter state."
            );

        private AccountedFailure Accept(string code, TimeSpan? delay) =>
            IsCode(code)
                ? new(code, delay)
                : throw new InvalidOperationException(
                    $"An {Name} failure code must be nonblank and at most {MaximumCodeLength} characters."
                );
    }
}

// A normalized decision: a null RetryDelay dead-letters the message.
internal readonly record struct AccountedFailure(string Code, TimeSpan? RetryDelay)
{
    // Binds @code, @deadLetter and @delay for a role's accounting UPDATE.
    internal void AddParameters(DbCommand command)
    {
        PostgresCommands.Parameter(command, "code", Code);
        PostgresCommands.Parameter(command, "deadLetter", RetryDelay is null);
        PostgresCommands.Parameter(command, "delay", RetryDelay ?? TimeSpan.Zero);
    }
}
