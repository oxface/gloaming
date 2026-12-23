using System.Text;
using Gloaming.Messaging.RabbitMQ;
using Gloaming.Tests.Infrastructure;
using RabbitMQ.Client;
using RabbitMQ.Client.Events;
using RabbitMQ.Client.Exceptions;

namespace Gloaming.Messaging.RabbitMQ.IntegrationTests;

public sealed class LifecycleTests(RabbitMqFixture rabbit) : IClassFixture<RabbitMqFixture>
{
    // A wait that should already have ended times out instead of hanging the run.
    private static readonly TimeSpan Bound = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task SessionSetup_FailingAfterAChannelWasAcquired_KeepsTheNativeErrorAndClosesTheChannel()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        IChannel? acquired = null;
        IChannel? failed = null;
        var failure = await Assert.ThrowsAsync<OperationInterruptedException>(async () =>
        {
            await using var session = await OpenAsync(token);
            acquired = await session.CreateChannelAsync(cancellationToken: token);
            failed = await session.CreateChannelAsync(cancellationToken: token);
            await failed.QueueDeclarePassiveAsync("missing-" + Guid.NewGuid().ToString("N"), token);
        });
        Assert.NotNull(failure.ShutdownReason);
        Assert.Equal(404, failure.ShutdownReason.ReplyCode);
        Assert.NotNull(acquired);
        Assert.NotNull(failed);
        Assert.False(acquired.IsOpen);
        Assert.False(failed.IsOpen);
    }

    [Fact]
    public async Task TerminalWait_WhenALaterCreatedChannelFails_ReturnsThatReasonDespiteALaterStop()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var stopping = new CancellationTokenSource();
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var terminal = session.WaitForTerminalShutdownAsync(stopping.Token);
        var later = await session.CreateChannelAsync(cancellationToken: token);
        var failure = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            later.QueueDeclarePassiveAsync("missing-" + Guid.NewGuid().ToString("N"), token)
        );
        Assert.Same(failure.ShutdownReason, await terminal.WaitAsync(token));
        stopping.Cancel();
        await session.DisposeAsync();
        Assert.Same(failure.ShutdownReason, await terminal);
    }

    [Fact]
    public async Task ChannelCreatedOnTheConnection_ClosedByTheBroker_IsNotSessionLoss()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var owned = await session.CreateChannelAsync(cancellationToken: token);
        var terminal = session.WaitForTerminalShutdownAsync(token);
        await using (
            var probe = await session.Connection.CreateChannelAsync(cancellationToken: token)
        )
        {
            var missing = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
                probe.QueueDeclarePassiveAsync("missing-" + Guid.NewGuid().ToString("N"), token)
            );
            Assert.NotNull(missing.ShutdownReason);
            Assert.Equal(404, missing.ShutdownReason.ReplyCode);
            Assert.False(probe.IsOpen);
        }

        Assert.True(session.Connection.IsOpen);
        Assert.True(owned.IsOpen);
        Assert.False(terminal.IsCompleted);

        // The session keeps the first loss it sees, so reporting this one proves it saw none before.
        var failure = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            owned.QueueDeclarePassiveAsync("missing-" + Guid.NewGuid().ToString("N"), token)
        );
        Assert.Same(failure.ShutdownReason, await terminal.WaitAsync(token));
    }

    [Fact]
    public async Task TerminalWait_WithAStoppedToken_EndsCancelledBeforeAndAfterAChannelLoss()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var stopping = new CancellationTokenSource();
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var terminal = session.WaitForTerminalShutdownAsync(stopping.Token);
        stopping.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            terminal.WaitAsync(Bound, token)
        );

        var channel = await session.CreateChannelAsync(cancellationToken: token);
        var failure = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            channel.QueueDeclarePassiveAsync("missing-" + Guid.NewGuid().ToString("N"), token)
        );
        // A stop already signalled when the wait begins wins over the retained failure.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            session.WaitForTerminalShutdownAsync(stopping.Token).WaitAsync(Bound, token)
        );
        Assert.Same(
            failure.ShutdownReason,
            await session.WaitForTerminalShutdownAsync(token).WaitAsync(token)
        );
    }

    [Fact]
    public async Task TerminalWait_OnSessionDisposal_EndsCancelledAndALaterWaitIsRejectedAsDisposed()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var first = session.WaitForTerminalShutdownAsync(token);
        var second = session.WaitForTerminalShutdownAsync(token);
        await session.CreateChannelAsync(cancellationToken: token);
        await session.DisposeAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            first.WaitAsync(Bound, token)
        );
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            second.WaitAsync(Bound, token)
        );
        Assert.False(token.IsCancellationRequested);
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.WaitForTerminalShutdownAsync(token)
        );
    }

    [Fact]
    public async Task ChannelCreation_RacingRepeatedDisposal_LeavesNoOwnedChannelOpen()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var first = await session.CreateChannelAsync(cancellationToken: token);
        var pending = Enumerable
            .Range(0, 16)
            .Select(_ => session.CreateChannelAsync(cancellationToken: token))
            .ToArray();
        var closers = Enumerable.Range(0, 8).Select(_ => session.DisposeAsync().AsTask()).ToArray();
        List<IChannel> acquired = [first];
        foreach (var creation in pending)
        {
            try
            {
                acquired.Add(await creation);
            }
            catch (ObjectDisposedException) { }
        }

        await Task.WhenAll(closers).WaitAsync(token);
        Assert.All(acquired, channel => Assert.False(channel.IsOpen));
        await Assert.ThrowsAsync<ObjectDisposedException>(() =>
            session.CreateChannelAsync(cancellationToken: token)
        );
    }

    [Fact]
    public async Task ChannelCreation_DuringDisposal_IsRejectedAsDisposed()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var channel = await session.CreateChannelAsync(cancellationToken: token);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        channel.ChannelShutdownAsync += async (_, _) =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        Task disposal = session.DisposeAsync().AsTask();
        try
        {
            await entered.Task.WaitAsync(token);
            await Assert.ThrowsAsync<ObjectDisposedException>(() =>
                session.CreateChannelAsync(cancellationToken: token)
            );
        }
        finally
        {
            release.TrySetResult();
            await disposal.WaitAsync(token);
        }

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => session.DisposeAsync().AsTask()));
        Assert.False(channel.IsOpen);
    }

    [Fact]
    public async Task TerminalWait_BegunAfterAChannelLoss_ReturnsTheFirstReasonEvenAfterASecondLoss()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        await using var session = await OpenAsync(token);
        var failed = await session.CreateChannelAsync(cancellationToken: token);
        var surviving = await session.CreateChannelAsync(cancellationToken: token);
        var failure = await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            failed.QueueDeclarePassiveAsync("missing-" + Guid.NewGuid().ToString("N"), token)
        );
        Assert.NotNull(failure.ShutdownReason);
        Assert.True(surviving.IsOpen);
        Assert.Same(
            failure.ShutdownReason,
            await session.WaitForTerminalShutdownAsync(token).WaitAsync(token)
        );
        Assert.Equal(404, failure.ShutdownReason.ReplyCode);
        var closed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        surviving.ChannelShutdownAsync += (_, _) =>
        {
            closed.TrySetResult();
            return Task.CompletedTask;
        };
        await Assert.ThrowsAsync<OperationInterruptedException>(() =>
            surviving.QueueDeclarePassiveAsync(
                "also-missing-" + Guid.NewGuid().ToString("N"),
                token
            )
        );
        await closed.Task.WaitAsync(token);
        // A later loss does not replace the first reason.
        Assert.Same(
            failure.ShutdownReason,
            await session.WaitForTerminalShutdownAsync(token).WaitAsync(token)
        );
    }

    [Fact]
    public async Task UnacknowledgedDelivery_AfterSessionDisposal_IsRedeliveredToANewSession()
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        var factory = Factory();
        await using var session = await RabbitMqSession.OpenAsync(
            factory,
            TimeSpan.FromSeconds(5),
            cancellationToken: token
        );
        var publisher = await session.CreateChannelAsync(new(true, true), token);
        var intake = await session.CreateChannelAsync(cancellationToken: token);
        var queue = await intake.QueueDeclareAsync(
            "session-proof-" + Guid.NewGuid().ToString("N"),
            durable: true,
            exclusive: false,
            autoDelete: false,
            cancellationToken: token
        );
        string id = Guid.NewGuid().ToString("D");
        await publisher.BasicPublishAsync(
            "",
            queue.QueueName,
            true,
            new BasicProperties { Persistent = true, MessageId = id },
            Encoding.UTF8.GetBytes("retained"),
            token
        );
        var first = await intake.BasicGetAsync(queue.QueueName, false, token);
        Assert.NotNull(first);
        Assert.Equal(id, first.BasicProperties.MessageId);
        // The channel uses the caller's factory value, not the client default of 20 s, and the
        // session changes nothing on the factory.
        Assert.Equal(TimeSpan.FromSeconds(5), publisher.ContinuationTimeout);
        Assert.Equal(TimeSpan.FromSeconds(5), factory.ContinuationTimeout);
        Assert.False(factory.AutomaticRecoveryEnabled);
        await session.DisposeAsync();
        Assert.False(publisher.IsOpen);
        Assert.False(intake.IsOpen);

        await using var replacement = await OpenAsync(token);
        var recovered = await replacement.CreateChannelAsync(cancellationToken: token);
        var redelivery = await recovered.BasicGetAsync(queue.QueueName, false, token);
        Assert.NotNull(redelivery);
        Assert.True(redelivery.Redelivered);
        Assert.Equal(id, redelivery.BasicProperties.MessageId);
        Assert.Equal("retained", Encoding.UTF8.GetString(redelivery.Body.Span));
        await recovered.BasicAckAsync(redelivery.DeliveryTag, false, token);
        await recovered.QueueDeleteAsync(queue.QueueName, cancellationToken: token);
    }

    private Task<RabbitMqSession> OpenAsync(CancellationToken token) =>
        RabbitMqSession.OpenAsync(Factory(), TimeSpan.FromSeconds(5), cancellationToken: token);

    private ConnectionFactory Factory() =>
        new()
        {
            Uri = new Uri(rabbit.ConnectionString),
            AutomaticRecoveryEnabled = false,
            ContinuationTimeout = TimeSpan.FromSeconds(5),
        };
}
