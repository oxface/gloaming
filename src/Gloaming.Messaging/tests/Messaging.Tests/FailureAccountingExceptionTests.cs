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
}
