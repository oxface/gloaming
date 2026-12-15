using System.Diagnostics;
using System.Globalization;
using System.Text;
using Confluent.Kafka;
using Gloaming.Messaging;

namespace Gloaming.Samples.Messaging.Worker.Transport;

// Logical routing is consumer policy; the physical topic is explicitly configured.
public sealed class KafkaExportPublisher(IProducer<byte[], byte[]> producer, string topic)
    : IMessagePublisher
{
    /// <summary>
    /// Builds the producer this publisher expects: every in-sync replica acknowledges a record
    /// (<see cref="Acks.All"/>) and the idempotent producer keeps its own retries from writing
    /// duplicates. Bootstrap servers, credentials, TLS and timeouts stay with the host.
    /// </summary>
    public static IProducer<byte[], byte[]> CreateProducer(ProducerConfig config) =>
        new ProducerBuilder<byte[], byte[]>(
            new ProducerConfig(new Dictionary<string, string>(config))
            {
                Acks = Acks.All,
                EnableIdempotence = true,
            }
        ).Build();

    /// <summary>
    /// Returns only when the broker reports the record as persisted. A failed, unconfirmed or
    /// cancelled publication throws and the outbox retries the message later. Cancellation
    /// does not withdraw a record the producer already queued, so receivers deduplicate.
    /// </summary>
    public async Task PublishAsync(OutgoingMessage message, CancellationToken cancellationToken)
    {
        if (
            message.RouteKey != "exports.render"
            || message.MessageName != "exports.render"
            || message.SchemaVersion is not (1 or 2)
        )
            throw new InvalidDataException(
                "Only exports.render v1/v2 is routed by this publisher."
            );

        var headers = new Headers
        {
            { "message-id", Text(message.MessageId.ToString()) },
            { "message-name", Text(message.MessageName) },
            { "producer-module", Text("exports") },
            {
                "schema-version",
                Text(message.SchemaVersion.ToString(CultureInfo.InvariantCulture))
            },
        };
        Add(headers, "tenant-key", message.TenantKey);
        Add(headers, "correlation-id", message.CorrelationId);
        Add(headers, "causation-id", message.CausationId);

        // Prefer the active publication context as one coherent parent/state pair. Without an
        // activity, fall back to the explicitly retained context.
        var current = Activity.Current;
        Add(headers, "traceparent", current?.Id ?? message.TraceParent);
        Add(headers, "tracestate", current is null ? message.TraceState : current.TraceStateString);

        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(TimeSpan.FromSeconds(5));
        var report = await producer.ProduceAsync(
            topic,
            new Message<byte[], byte[]>
            {
                // A stable partitioning key keeps a repeated publication next to its original;
                // it is neither delivery identity nor a credential.
                Key = Text(message.MessageId.ToString()),
                Value = Text(message.Payload.GetRawText()),
                Headers = headers,
            },
            bounded.Token
        );

        // Acks.All, as CreateProducer sets, reports Persisted. Anything else, for example a
        // producer built without acknowledgements, proves nothing about the broker, so the
        // outbox must retry.
        if (report.Status != PersistenceStatus.Persisted)
            throw new InvalidOperationException(
                $"Kafka reported {report.Status} for the export record, not Persisted."
            );
    }

    private static void Add(Headers headers, string key, string? value)
    {
        if (value is not null)
            headers.Add(key, Text(value));
    }

    private static byte[] Text(string value) => Encoding.UTF8.GetBytes(value);
}
