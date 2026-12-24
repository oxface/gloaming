using System.Text.Json;

namespace Gloaming.Messaging.Envelope.Tests;

internal static class EnvelopeSamples
{
    internal const string Parent = "00-12345678901234567890123456789012-1234567890123456-01";

    internal static readonly Guid MessageId = Guid.Parse("5b0f3f5e-0d0b-4a53-9a29-6f8a7e3c1d42");

    internal static OutgoingMessage Complete(string payload = """{"Pages":3}""") =>
        new(
            MessageId,
            "exports.route",
            "exports.render",
            2,
            JsonElement.Parse(payload, default),
            "tenant-ä",
            "conversation",
            "cause",
            Parent,
            "vendor=x"
        );

    internal static OutgoingMessage Minimal() =>
        new(
            MessageId,
            "exports.route",
            "exports.render",
            2,
            JsonElement.Parse("""{"Pages":3}""", default)
        );
}
