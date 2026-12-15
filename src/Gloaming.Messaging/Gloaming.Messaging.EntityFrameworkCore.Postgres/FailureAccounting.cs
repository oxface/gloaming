using System.Data.Common;
using System.Diagnostics.CodeAnalysis;

namespace Gloaming.Messaging.EntityFrameworkCore.Postgres;

// Failure accounting shared by the inbox and outbox. It turns a consumer decision into the
// stored code and retry delay, enforcing the code rule and the nonnegative retry-delay rule
// before any accounting write; a zero delay makes the message eligible again at once. Each
// role keeps its own locking, fence and UPDATE.
internal static class FailureAccounting
{
    // Matches the varchar(128) last_failure_code column of both fixed tables.
    internal const int MaximumCodeLength = 128;

    internal static AccountedFailure Normalize(InboxFailureDecision? decision) =>
        decision switch
        {
            InboxFailureDecision.RetryAfter retry => Retry("inbox", retry.Delay, retry.Code),
            InboxFailureDecision.DeadLetter deadLetter => Accept("inbox", deadLetter.Code, null),
            _ => throw InvalidDecision("inbox"),
        };

    internal static AccountedFailure Normalize(OutboxFailureDecision? decision) =>
        decision switch
        {
            OutboxFailureDecision.RetryAfter retry => Retry("outbox", retry.Delay, retry.Code),
            OutboxFailureDecision.DeadLetter deadLetter => Accept("outbox", deadLetter.Code, null),
            _ => throw InvalidDecision("outbox"),
        };

    // Registration applies the same rule to the configured default retry delays.
    internal static bool AdmitsRetryDelay(TimeSpan delay) => delay >= TimeSpan.Zero;

    internal static bool IsCode([NotNullWhen(true)] string? code) =>
        !string.IsNullOrWhiteSpace(code) && code.Length <= MaximumCodeLength;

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
