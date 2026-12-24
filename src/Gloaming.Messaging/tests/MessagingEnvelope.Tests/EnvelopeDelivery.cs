using System.Text;

namespace Gloaming.Messaging.Envelope.Tests;

// One written message as a receiver gets it from its broker. A case changes one part, named as the
// header is on both brokers, and reads the envelope back.
public abstract class EnvelopeDelivery
{
    public abstract byte[] Body { get; set; }

    public abstract void Remove(string name);

    // Null leaves the name in place without a value.
    public abstract void Replace(string name, byte[]? value);

    // The schema version has its own form on each broker.
    public abstract void SetSchemaVersion(int version);

    public abstract IncomingMessage Read(string producerKey);

    public void ReplaceText(string name, string value) =>
        Replace(name, Encoding.UTF8.GetBytes(value));

    public MessageEnvelopeFailure Refusal(string producerKey) =>
        Assert.Throws<MessageEnvelopeException>(() => Read(producerKey)).Reason;
}
