using System.Globalization;
using System.Text;
using System.Text.Json;
using Confluent.Kafka;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Samples.Messaging.Rendering;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Samples.Messaging.Worker.Transport;

public sealed class KafkaRenderReceiver(
    IConsumer<byte[], byte[]> consumer,
    IServiceScopeFactory scopes
)
{
    private static readonly UTF8Encoding Strict = new(false, throwOnInvalidBytes: true);

    /// <summary>
    /// Builds a consumer subscribed to <paramref name="topic"/> that never commits or stores a
    /// position by itself, so only <see cref="ReceiveAsync"/> advances the group, and that
    /// returns only records. The group, bootstrap servers, credentials and TLS stay with the
    /// host. The host must also choose <see cref="ConsumerConfig.AutoOffsetReset"/>: it decides
    /// where a group with no usable committed position starts, and so whether a record that
    /// failed before its first position commit is received again.
    /// </summary>
    /// <exception cref="ArgumentException">No reset policy is set.</exception>
    public static IConsumer<byte[], byte[]> CreateConsumer(ConsumerConfig config, string topic)
    {
        if (config.AutoOffsetReset is null)
            throw new ArgumentException(
                "Choose ConsumerConfig.AutoOffsetReset; Confluent's default Latest skips retained work.",
                nameof(config)
            );

        var consumer = new ConsumerBuilder<byte[], byte[]>(
            new ConsumerConfig(new Dictionary<string, string>(config))
            {
                EnableAutoCommit = false,
                EnableAutoOffsetStore = false,
                EnablePartitionEof = false,
            }
        ).Build();
        consumer.Subscribe(topic);
        return consumer;
    }

    /// <summary>
    /// Admits trusted transport metadata and the render command before durable intake. Every
    /// permanent failure here is an <see cref="InvalidDataException"/>; inbox intake checks the
    /// payload's size afterwards (see <see cref="ReceiveAsync"/>).
    /// </summary>
    public static IncomingMessage Parse(ConsumeResult<byte[], byte[]> record)
    {
        var headers = record.Message.Headers ?? [];
        if (
            record.Message.Value is null
            || !Guid.TryParse(Header(headers, "message-id"), out Guid id)
            || Header(headers, "producer-module") != "exports"
            || Header(headers, "message-name") is not { } name
            || !int.TryParse(
                Header(headers, "schema-version"),
                NumberStyles.None,
                CultureInfo.InvariantCulture,
                out int version
            )
        )
            throw new InvalidDataException("Export transport metadata is invalid.");

        IncomingMessage message;
        try
        {
            using var document = JsonDocument.Parse(record.Message.Value);
            message = new IncomingMessage(
                id,
                "exports",
                name,
                version,
                document.RootElement,
                Header(headers, "tenant-key"),
                Header(headers, "correlation-id"),
                Header(headers, "causation-id"),
                DiagnosticHeader(headers, "traceparent"),
                DiagnosticHeader(headers, "tracestate")
            );
        }
        catch (Exception failure) when (failure is JsonException or ArgumentException)
        {
            throw new InvalidDataException("The export record envelope is malformed.", failure);
        }

        RenderExportHandler.Validate(message);
        return message;
    }

    /// <summary>
    /// Commits the record's inbox intake, then commits the record's position for the group.
    /// A failure before the position commit propagates without committing it, so a restarted
    /// member resumes at this record, provided the group has a usable committed position or
    /// the host's reset policy replays retained records (Confluent's default <c>Latest</c> does
    /// not: a group with no committed position then starts after the record). If the intake had
    /// committed, the inbox reports the redelivery as already received. A failure of the
    /// position commit itself leaves its outcome uncertain; either outcome is safe, because the
    /// intake has already committed. A permanently inadmissible record fails before anything
    /// commits: <see cref="Parse"/> throws <see cref="InvalidDataException"/>, or inbox intake
    /// throws <see cref="System.Text.Json.JsonException"/> for a payload beyond the inbox's budget.
    /// </summary>
    public async Task<InboxReceiveResult> ReceiveAsync(
        ConsumeResult<byte[], byte[]> record,
        CancellationToken cancellationToken
    )
    {
        var message = Parse(record);
        InboxReceiveResult result;
        await using (var scope = scopes.CreateAsyncScope())
        {
            var database = scope.ServiceProvider.GetRequiredService<RenderDbContext>();
            await using var transaction = await database.Database.BeginTransactionAsync(
                cancellationToken
            );
            result = await scope
                .ServiceProvider.GetRequiredService<IInbox<RenderDbContext>>()
                .ReceiveAsync(
                    transaction.GetDbTransaction(),
                    RenderExportHandler.Subscription,
                    message,
                    cancellationToken
                );
            await transaction.CommitAsync(cancellationToken);
        }

        // Kafka commits the next position of the partition, not this record alone, so it
        // happens only after this record's intake committed.
        consumer.Commit(record);
        return result;
    }

    /// <summary>
    /// Receives one record at a time on the calling thread until cancelled or until a record
    /// fails. A failure, including a permanently inadmissible record, stops the loop without
    /// processing later records. A failure before <c>Commit(record)</c> leaves the position
    /// where it was; an exception from that call leaves its outcome uncertain (see
    /// <see cref="ReceiveAsync"/>). The consumer has already fetched past the record, so close
    /// it before receiving again. A new consumer resumes from a usable committed position;
    /// without one, it starts where the host's reset policy says, which skips the failed record
    /// unless that policy replays it.
    /// <see cref="IConsumer{TKey, TValue}.Consume(CancellationToken)"/> blocks the calling
    /// thread while it waits, and the loop waits for each intake on that thread too, so run it
    /// on a thread of its own, as <see cref="KafkaIntakeWorker"/> does.
    /// </summary>
    public void Run(CancellationToken cancellationToken)
    {
        while (true)
        {
            var record = consumer.Consume(cancellationToken);
            ReceiveAsync(record, cancellationToken).GetAwaiter().GetResult();
        }
    }

    // Diagnostic metadata must not reject an otherwise valid business delivery.
    private static string? DiagnosticHeader(Headers headers, string key) =>
        headers.TryGetLastBytes(key, out byte[] bytes) && bytes is not null
            ? Encoding.UTF8.GetString(bytes)
            : null;

    // Identity and routing metadata appear at most once and are valid UTF-8.
    private static string? Header(Headers headers, string key)
    {
        string? value = null;
        foreach (var header in headers)
        {
            if (header.Key != key)
                continue;
            if (value is not null || header.GetValueBytes() is not { } bytes)
                throw new InvalidDataException($"The {key} header must appear once with a value.");

            try
            {
                value = Strict.GetString(bytes);
            }
            catch (DecoderFallbackException failure)
            {
                throw new InvalidDataException($"The {key} header is not UTF-8 text.", failure);
            }
        }

        return value;
    }
}
