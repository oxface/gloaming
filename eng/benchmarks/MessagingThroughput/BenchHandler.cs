using Gloaming.Messaging;

namespace MessagingThroughput;

internal sealed class BenchHandler(HandlerWork work, InboxTimes times) : IInboxHandler<Store>
{
    public async Task HandleAsync(InboxDelivery delivery, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref times.HandlerCalls);
        if (work.Kind == WorkKind.TwentyMs)
            await Task.Delay(20, cancellationToken);
        if (work.Kind == WorkKind.OneRow)
        {
            await using var command = delivery.Transaction.Connection!.CreateCommand();
            command.Transaction = delivery.Transaction;
            command.CommandText = "INSERT INTO bench.effects (id, amount) VALUES (@id, @amount)";
            Producing.Add(command, "id", delivery.Message.MessageId);
            Producing.Add(command, "amount", 12.5m);
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        times.Handled.GetOrAdd(delivery.Transaction, _ => []).Add(delivery.Message.MessageId);
    }
}
