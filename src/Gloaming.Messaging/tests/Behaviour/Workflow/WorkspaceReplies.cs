using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowBehaviour;

internal sealed class WorkspaceReplies(
    WorkflowDatabase database,
    IWorkflow<SetupWorkspace, WorkspaceState> workflow
) : EfInboxHandler<WorkflowDatabase>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken cancellationToken
    ) =>
        _ = await workflow.HandleReplyAsync(
            transaction,
            new(Guid.Parse(message.CorrelationId!), message.TenantKey),
            message,
            cancellationToken
        );
}
