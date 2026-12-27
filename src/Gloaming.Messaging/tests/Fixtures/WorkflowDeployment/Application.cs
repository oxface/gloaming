using System.Text.Json;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Messaging.WorkflowDeploymentProof;

// Each invocation is one finite command over the stored rows. Tests run commands in-process
// through RunAsync, each with a fresh provider, and launch Main only to kill a turn mid-save.
public static class Application
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string Subscription = "export-replies";
    internal static readonly StorageTable WorkflowTable = new("exports", "processes");
    internal static readonly StorageTable OutboxTable = new("exports", "outgoing");
    internal static readonly StorageTable InboxTable = new("exports", "incoming");

    public static async Task<int> Main(string[] args)
    {
        var connection = Environment.GetEnvironmentVariable("WORKFLOW_DEPLOYMENT_CONNECTION");
        if (connection is null)
        {
            Console.Error.WriteLine("Set WORKFLOW_DEPLOYMENT_CONNECTION.");
            return 10;
        }

        var mode = Environment.GetEnvironmentVariable("WORKFLOW_DEPLOYMENT_MODE") ?? "compatible";
        var pause = Environment.GetEnvironmentVariable("WORKFLOW_DEPLOYMENT_PAUSE_AFTER_SAVE");
        return await RunAsync(connection, mode, args, new SaveCut(pause == "true"));
    }

    public static Task<int> RunAsync(string connection, string mode, string[] args) =>
        RunAsync(connection, mode, args, new SaveCut(false));

    private static async Task<int> RunAsync(
        string connection,
        string mode,
        string[] args,
        SaveCut cut
    )
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(60));
        var token = deadline.Token;
        try
        {
            var failures = new RecordedFailureTypes();
            var services = new ServiceCollection();
            services.AddLogging(logging => logging.AddProvider(failures));
            services.AddSingleton(cut);
            services.AddDbContext<DeploymentDatabase>(options => options.UseNpgsql(connection));
            services.AddPostgresOutbox<DeploymentDatabase>(OutboxTable);
            services.AddPostgresInbox<DeploymentDatabase>(InboxTable);
            services.AddPostgresInboxProcessor<DeploymentDatabase>(
                InboxTable,
                TimeSpan.FromMilliseconds(1)
            );
            services.AddPostgresWorkflow<DeploymentDatabase, ExportInput, ExportState>(
                WorkflowTable,
                Define(mode)
            );
            services.AddInboxHandler<DeploymentDatabase, ExportReplies>(Subscription);
            await using var provider = services.BuildServiceProvider(
                new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true }
            );
            await using var scope = provider.CreateAsyncScope();
            var database = scope.ServiceProvider.GetRequiredService<DeploymentDatabase>();
            var workflow = scope.ServiceProvider.GetRequiredService<
                IWorkflow<ExportInput, ExportState>
            >();
            var action = args[0];
            if (action == "setup")
            {
                await database.Database.ExecuteSqlRawAsync("CREATE SCHEMA exports", token);
                await database.Database.ExecuteSqlRawAsync(
                    PostgresMessagingSchema.CreateWorkflowTableSql(WorkflowTable),
                    token
                );
                await database.CreateOutboxAsync(OutboxTable, token);
                await database.CreateInboxAsync(InboxTable, token);
                return 0;
            }

            if (action == "process")
            {
                var result = await scope.ServiceProvider.ProcessNextAsync<DeploymentDatabase>(
                    Subscription,
                    token
                );
                Console.WriteLine($"PROCESS {result}");
                if (result != InboxProcessingResult.FailureRecorded)
                    return 0;

                // The processor recorded and logged the failure; report only its type.
                Console.Error.WriteLine($"FAILED {failures.Last}");
                return 10;
            }

            var key = new WorkflowKey(Guid.Parse(args[1]));
            await using var transaction = await database.Database.BeginTransactionAsync(token);
            var native = transaction.GetDbTransaction();
            if (action == "read")
            {
                Print(await workflow.ReadAsync(native, key, token));
                return 0;
            }

            switch (action)
            {
                case "start":
                    var input = JsonSerializer.Deserialize<ExportInput>(
                        await File.ReadAllTextAsync(args[2], token),
                        Json
                    ) ?? throw new JsonException("Input must not be null.");
                    Print(await workflow.StartAsync(native, key, input, token));
                    break;
                case "receive":
                    // Finite proof intake: a real transport must validate producer/admission and carry this metadata.
                    var pending = await workflow.ReadAsync(native, key, token);
                    using (
                        var payload = JsonDocument.Parse(
                            await File.ReadAllTextAsync(args[2], token)
                        )
                    )
                    {
                        var reply = new IncomingMessage(
                            Guid.Parse(args[3]),
                            "renderer",
                            "export.prepared",
                            1,
                            payload.RootElement,
                            correlationId: key.Id.ToString("D"),
                            causationId: pending!.PendingCommandId!.Value.ToString("D")
                        );
                        await scope
                            .ServiceProvider.GetRequiredService<IInbox<DeploymentDatabase>>()
                            .ReceiveAsync(native, Subscription, reply, token);
                    }

                    break;
                case "signal":
                    Print(await workflow.SignalAsync(native, key, new ApproveExport(), token));
                    break;
                default:
                    throw new ArgumentException(
                        "Use setup, start, receive, process, read or signal."
                    );
            }

            await transaction.CommitAsync(token);
            Console.WriteLine("COMMITTED");
            return 0;
        }
        catch (Exception failure)
        {
            // Do not print connection strings, input/payloads or provider diagnostics.
            Console.Error.WriteLine($"FAILED {failure.GetType().Name}");
            return 10;
        }
    }

    private static void Print(WorkflowSnapshot<ExportState>? snapshot) =>
        Console.WriteLine("SNAPSHOT " + JsonSerializer.Serialize(snapshot, Json));

    private static WorkflowDefinition<ExportInput, ExportState> Define(string mode)
    {
        var version = mode == "incompatible" ? 2 : 1;
        var continuation = mode == "missing-binding" ? "prepared-renamed" : "prepared";
        var replySchema = mode == "wire-break" ? 2 : 1;
        return new WorkflowBuilder<ExportInput, ExportState>("document-export", version, Json)
            .StartWith(new Start(continuation))
            .OnReply<PreparedReply>(continuation, "export.prepared", replySchema, new Prepared())
            .OnSignal<ApproveExport>("approve", new Approve())
            .Build();
    }

    private sealed class Start(string continuation)
        : IWorkflowStartHandler<ExportInput, ExportState>
    {
        public WorkflowTurn<ExportState> Handle(WorkflowContext context, ExportInput input)
        {
            Console.WriteLine("METHOD start");
            if (input.ExportId == Guid.Empty || input.Format != "pdf")
                throw new InvalidDataException("Unsupported export input.");

            return WorkflowTurn.Request(
                new ExportState(input.ExportId, input.Format, "preparing"),
                OutgoingMessage.FromPayload(
                    context.CommandId,
                    "export.prepare",
                    "export.prepare",
                    1,
                    new { input.ExportId, input.Format },
                    Json,
                    correlationId: context.Key.Id.ToString("D")
                ),
                continuation
            );
        }
    }

    private sealed class Prepared : IWorkflowReplyHandler<ExportState, PreparedReply>
    {
        public WorkflowTurn<ExportState> Handle(
            WorkflowContext context,
            ExportState state,
            PreparedReply reply
        )
        {
            Console.WriteLine("METHOD prepared");
            if (reply.ExportId != state.ExportId)
                throw new InvalidDataException("Outcome belongs to another export.");

            if (!reply.Succeeded)
                return WorkflowTurn.Complete(state with { Phase = "refused" });

            return WorkflowTurn.WaitForInput(state with { Phase = "awaiting-approval" }, "approve");
        }
    }

    private sealed class Approve : IWorkflowSignalHandler<ExportState, ApproveExport>
    {
        public WorkflowTurn<ExportState> Handle(
            WorkflowContext context,
            ExportState state,
            ApproveExport signal
        )
        {
            Console.WriteLine("METHOD approve");
            return WorkflowTurn.Complete(state with { Phase = "ready" });
        }
    }
}
