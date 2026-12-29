namespace Gloaming.Messaging.Tests;

public sealed class FailureAccountingExceptionTests
{
    // The original failure is the inner exception; the accounting failure is a property, which
    // the native description would leave out of a log.
    [Fact]
    public void AccountingException_ForInboxOrOutbox_KeepsAndDescribesBothFailures()
    {
        var original = new IOException("original failure");
        var accounting = new TimeoutException("accounting failure");

        var inbox = new InboxFailureAccountingException(
            "subscription",
            "producer",
            Guid.NewGuid(),
            original,
            accounting
        );
        var outbox = new OutboxFailureAccountingException(Guid.NewGuid(), original, accounting);

        Assert.Same(accounting, inbox.AccountingFailure);
        Assert.Same(accounting, outbox.AccountingFailure);
        Assert.All(new Exception[] { inbox, outbox }, failure =>
        {
            Assert.Same(original, failure.InnerException);
            Assert.Contains(original.Message, failure.ToString(), StringComparison.Ordinal);
            Assert.Contains(accounting.Message, failure.ToString(), StringComparison.Ordinal);
        });
    }

    // A log of the dispatch keeps every unconfirmed message and why, and not what an unreadable envelope
    // quoted.
    [Fact]
    public void OutcomeException_WithUnconfirmedMessages_DescribesEachWithoutAnUnreadableValue()
    {
        const string secret = "secret-4111";
        var completion = new IOException("connection lost");
        var accepted = new OutboxCompletionException(Guid.NewGuid(), completion);
        var acceptedLater = new OutboxCompletionException(
            Guid.NewGuid(),
            new TimeoutException("commit timed out")
        );
        var failed = new OutboxFailureAccountingException(
            Guid.NewGuid(),
            new TimeoutException("broker silent"),
            new InvalidOperationException("policy threw")
        );
        var unreadable = new OutboxFailureAccountingException(
            Guid.NewGuid(),
            new FormatException(secret),
            new IOException("refused"),
            retainedEnvelopeUnreadable: true
        );

        var unconfirmed = new OutboxOutcomeNotConfirmedException(
            new(1, 0, 0),
            [accepted, acceptedLater],
            [failed, unreadable]
        );

        Assert.Same(completion, unconfirmed.InnerException);
        string text = unconfirmed.ToString();
        Assert.All(
            new[]
            {
                "connection lost",
                accepted.MessageId.ToString(),
                acceptedLater.MessageId.ToString(),
                "commit timed out",
                failed.MessageId.ToString(),
                "broker silent",
                "policy threw",
                unreadable.MessageId.ToString(),
                "System.FormatException",
                "refused",
            },
            part => Assert.Contains(part, text, StringComparison.Ordinal)
        );
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.Same(
            failed.AccountingFailure,
            new OutboxOutcomeNotConfirmedException(new(0, 0, 0), [], [failed]).InnerException
        );
    }
}
