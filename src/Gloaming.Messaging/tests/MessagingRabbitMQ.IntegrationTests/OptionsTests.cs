using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Gloaming.Messaging.RabbitMQ.IntegrationTests;

public sealed class OptionsTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(long.MaxValue)]
    public async Task CloseTimeout_NotPositiveOrTooLarge_IsRejectedBeforeConnecting(long closeTicks)
    {
        // Nothing listens on port 1: a validation after connecting would fail differently.
        var factory = new ConnectionFactory { Uri = new Uri("amqp://127.0.0.1:1") };

        var failure = await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            RabbitMqSession.OpenAsync(
                factory,
                TimeSpan.FromTicks(closeTicks),
                cancellationToken: TestContext.Current.CancellationToken
            )
        );
        Assert.Equal("connectionCloseTimeout", failure.ParamName);
    }
}
