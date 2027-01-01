using Gloaming.Messaging.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

// The context's transactions, each begun only when its caller and another one have met.
internal sealed class MeetingSource(
    EfInboxTransactionSource<WorkflowDatabase> source,
    Meeting meeting
) : IInboxTransactionSource<WorkflowDatabase>
{
    public async Task<IInboxTransaction> BeginAsync(CancellationToken cancellationToken)
    {
        await meeting.ArriveAsync(cancellationToken);
        return await source.BeginAsync(cancellationToken);
    }
}
