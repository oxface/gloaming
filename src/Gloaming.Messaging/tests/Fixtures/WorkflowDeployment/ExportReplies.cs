using System.Data.Common;
using Gloaming.Messaging.EntityFrameworkCore;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

internal sealed class ExportReplies(
    DeploymentDatabase database,
    IWorkflow<ExportInput, ExportState> workflow
) : EfInboxHandler<DeploymentDatabase>(database)
{
    protected override async Task HandleAsync(
        IncomingMessage message,
        DbTransaction transaction,
        CancellationToken token
    )
    {
        if (message.ProducerKey != "renderer" || message.TenantKey is not null)
            throw new InvalidDataException("Unadmitted producer or tenant.");

        await workflow.HandleReplyAsync(
            transaction,
            new(Guid.Parse(message.CorrelationId!)),
            message,
            token
        );
    }
}
