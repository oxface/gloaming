using System.Text;
using Gloaming.Messaging.RabbitMQ;
using Microsoft.Extensions.Logging;
using RabbitMQ.Client;

namespace Gloaming.Messaging.RabbitMQ.IntegrationTests;

public sealed class NativeRecoveryTests(RecoveryBrokerFixture rabbit)
    : IClassFixture<RecoveryBrokerFixture>
{
    [Fact]
    public async Task OwnedChannels_AfterABrokerRestartWithNativeRecovery_ReopenAndStayUsable()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        // Like WorkflowBroker: keep the native default automatic recovery, without a terminal wait.
        await using var session = await RabbitMqSession.OpenAsync(
            new ConnectionFactory
            {
                Uri = new Uri(rabbit.ConnectionString),
                ContinuationTimeout = TimeSpan.FromSeconds(5),
            },
            TimeSpan.FromSeconds(5),
            cancellationToken: token
        );
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            session.WaitForTerminalShutdownAsync(token)
        );
        var commands = await session.CreateChannelAsync(new(true, true), token);
        var replies = await session.CreateChannelAsync(new(true, true), token);
        var intake = await session.CreateChannelAsync(cancellationToken: token);
        string queue = "session-recovery-" + Guid.NewGuid().ToString("N");
        await intake.QueueDeclareAsync(queue, true, false, false, cancellationToken: token);
        string first = Guid.NewGuid().ToString("D");
        await PublishAsync(commands, queue, first, token);
        var closed = new[] { commands, replies, intake }
            .Select(channel =>
            {
                var signal = new TaskCompletionSource(
                    TaskCreationOptions.RunContinuationsAsynchronously
                );
                channel.ChannelShutdownAsync += (_, _) =>
                {
                    signal.TrySetResult();
                    return Task.CompletedTask;
                };
                return signal.Task;
            })
            .ToArray();
        try
        {
            await rabbit.StopAsync(token);
            await Task.WhenAll(closed).WaitAsync(token);
            Assert.False(commands.IsOpen);
            Assert.False(replies.IsOpen);
            Assert.False(intake.IsOpen);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await rabbit.StartAsync(restore.Token);
        }

        // These are the original returned native channels, not replacements made by Gloaming.
        while (!commands.IsOpen || !replies.IsOpen || !intake.IsOpen)
            await Task.Delay(50, token);

        string second = Guid.NewGuid().ToString("D");
        string third = Guid.NewGuid().ToString("D");
        Assert.All(new[] { commands, replies, intake }, channel =>
            Assert.Equal(TimeSpan.FromSeconds(5), channel.ContinuationTimeout)
        );
        await PublishAsync(replies, queue, second, token);
        await PublishAsync(commands, queue, third, token);
        List<string?> delivered = [];
        for (int index = 0; index < 3; index++)
        {
            var delivery = await intake.BasicGetAsync(queue, false, token);
            Assert.NotNull(delivery);
            delivered.Add(delivery.BasicProperties.MessageId);
            Assert.Equal("original", Encoding.UTF8.GetString(delivery.Body.Span));
            await intake.BasicAckAsync(delivery.DeliveryTag, false, token);
        }

        Assert.Equal(new[] { first, second, third }.Order(), delivered.Order());
        await intake.QueueDeleteAsync(queue, cancellationToken: token);
        await session.DisposeAsync();
        Assert.All(new[] { commands, replies, intake }, channel => Assert.False(channel.IsOpen));
    }

    // A memory alarm blocks publication without ending the session. The terminal wait stays
    // pending, a publication cancelled while blocked leaves its channel open, and the same channel
    // confirms after the alarm clears. Cancellation does not establish rejection either.
    [Fact]
    public async Task ResourceAlarm_BlockingAPublication_IsNotSessionLossAndTheChannelConfirmsAfterwards()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(90));
        var token = deadline.Token;
        var diagnostics = new DiagnosticLevels();
        await using var session = await RabbitMqSession.OpenAsync(
            new ConnectionFactory
            {
                Uri = new Uri(rabbit.ConnectionString),
                AutomaticRecoveryEnabled = false,
                ContinuationTimeout = TimeSpan.FromSeconds(5),
            },
            TimeSpan.FromSeconds(5),
            diagnostics,
            token
        );
        var terminal = session.WaitForTerminalShutdownAsync(token);
        var publisher = await session.CreateChannelAsync(new(true, true), token);
        var intake = await session.CreateChannelAsync(cancellationToken: token);
        string queue = "session-alarm-" + Guid.NewGuid().ToString("N");
        await intake.QueueDeclareAsync(queue, true, false, false, cancellationToken: token);
        string held = Guid.NewGuid().ToString("D");
        try
        {
            await rabbit.BlockPublicationAsync(token);
            using var attempt = CancellationTokenSource.CreateLinkedTokenSource(token);
            var publication = PublishAsync(publisher, queue, held, attempt.Token);
            // The native blocked notification is the session's warning diagnostic.
            await diagnostics.Blocked.Task.WaitAsync(token);
            await attempt.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => publication);
            Assert.True(publisher.IsOpen);
        }
        finally
        {
            using var restore = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            await rabbit.UnblockPublicationAsync(restore.Token);
        }

        await diagnostics.Unblocked.Task.WaitAsync(token);
        string confirmed = Guid.NewGuid().ToString("D");
        await PublishAsync(publisher, queue, confirmed, token);
        List<string?> delivered = [];
        while (await intake.BasicGetAsync(queue, false, token) is { } delivery)
        {
            delivered.Add(delivery.BasicProperties.MessageId);
            await intake.BasicAckAsync(delivery.DeliveryTag, false, token);
        }

        // The held publication may still have been accepted after the alarm cleared.
        Assert.Contains(confirmed, delivered);
        Assert.All(delivered, id => Assert.Contains(id, new[] { held, confirmed }));
        await intake.QueueDeleteAsync(queue, cancellationToken: token);
        Assert.False(terminal.IsCompleted);
        await session.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            terminal.WaitAsync(TimeSpan.FromSeconds(10), token)
        );
    }

    private static async Task PublishAsync(
        IChannel channel,
        string queue,
        string id,
        CancellationToken token
    ) =>
        await channel.BasicPublishAsync(
            "",
            queue,
            true,
            new BasicProperties { Persistent = true, MessageId = id },
            Encoding.UTF8.GetBytes("original"),
            token
        );

    // The session logs blocked as a warning and unblocked as information; terminal loss is an
    // error. Levels identify the diagnostics without depending on their wording.
    private sealed class DiagnosticLevels : ILogger
    {
        internal TaskCompletionSource Blocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal TaskCompletionSource Unblocked { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (logLevel == LogLevel.Warning)
                Blocked.TrySetResult();
            else if (logLevel == LogLevel.Information && Blocked.Task.IsCompleted)
                Unblocked.TrySetResult();
        }
    }
}
