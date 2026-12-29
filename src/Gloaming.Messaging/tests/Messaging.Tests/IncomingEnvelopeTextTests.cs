using Gloaming.Messaging.TransportAuthoring;

namespace Gloaming.Messaging.Tests;

public sealed class IncomingEnvelopeTextTests
{
    [Fact]
    public void HeaderValue_InUtf8_IsDecoded() =>
        Assert.Equal(
            "tenant-ä",
            IncomingEnvelope.DecodeText("tenant-ä"u8, MessageEnvelopeFailure.InvalidText)
        );

    [Fact]
    public void HeaderValue_ThatIsNotUtf8_IsRefusedWithTheReasonOfItsPart()
    {
        var refused = Assert.Throws<MessageEnvelopeException>(() =>
            IncomingEnvelope.DecodeText(
                [(byte)'a', 0xff],
                MessageEnvelopeFailure.UnexpectedProducer
            )
        );

        Assert.Equal(MessageEnvelopeFailure.UnexpectedProducer, refused.Reason);
        Assert.NotNull(refused.InnerException);
    }
}
