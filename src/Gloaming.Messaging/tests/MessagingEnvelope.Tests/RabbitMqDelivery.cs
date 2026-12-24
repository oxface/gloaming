using System.Text;
using Gloaming.Messaging.RabbitMQ;
using RabbitMQ.Client;

namespace Gloaming.Messaging.Envelope.Tests;

internal sealed class RabbitMqDelivery : EnvelopeDelivery
{
    private readonly BasicProperties _properties;

    public RabbitMqDelivery(BasicProperties properties, byte[] body)
    {
        _properties = properties;
        Body = body;

        // The broker returns text headers as UTF-8 bytes.
        foreach (var (name, value) in properties.Headers!.ToArray())
            if (value is string text)
                properties.Headers![name] = Encoding.UTF8.GetBytes(text);
    }

    public override byte[] Body { get; set; }

    public override void Remove(string name)
    {
        if (!SetProperty(name, null))
            _properties.Headers!.Remove(name);
    }

    public override void Replace(string name, byte[]? value)
    {
        if (!SetProperty(name, value))
            _properties.Headers![name] = value;
    }

    public override void SetSchemaVersion(int version) =>
        _properties.Headers!["schema-version"] = version;

    public override IncomingMessage Read(string producerKey) =>
        RabbitMqEnvelope.Read(_properties, Body, producerKey);

    // AMQP has properties of its own for three of the values.
    private bool SetProperty(string name, byte[]? value)
    {
        string? text = value is null ? null : Encoding.UTF8.GetString(value);
        switch (name)
        {
            case "message-id":
                _properties.MessageId = text;
                return true;
            case "message-name":
                _properties.Type = text;
                return true;
            case "correlation-id":
                _properties.CorrelationId = text;
                return true;
            default:
                return false;
        }
    }
}
