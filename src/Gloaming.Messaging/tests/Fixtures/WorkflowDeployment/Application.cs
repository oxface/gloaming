using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Serialization;
using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.Hosting;
using Gloaming.Messaging.Postgres;
using Gloaming.Messaging.TestSupport;
using Gloaming.Messaging.Workflows;
using Gloaming.Messaging.Workflows.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Gloaming.Samples.WorkflowDeploymentDemo;

// Each invocation is one finite command over the stored rows. Tests run commands in-process
// through RunAsync, each with a fresh provider, and launch Main only to kill a turn mid-save.
public static class Application
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    internal const string Subscription = "export-replies";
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
            services.AddWorkflowValidation<DeploymentDatabase>();
            services.AddDbContext<DeploymentDatabase>(
                (resolved, options) =>
                    options
                        .UseNpgsql(connection)
                        .ConfigureGloamingCapabilities<DeploymentDatabase>(resolved)
            );
            services.AddPostgresOutbox<DeploymentDatabase>(OutboxTable);
            services.AddPostgresInbox<DeploymentDatabase>(InboxTable);
            services.AddPostgresInboxProcessor<DeploymentDatabase>(
                InboxTable,
                new(TimeSpan.FromMilliseconds(1))
            );
            services.AddWorkflow<DeploymentDatabase, ExportInput, ExportState>(Define(mode));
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
                await database.Database.EnsureCreatedAsync(token);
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
            if (action == "read")
            {
                Print(await workflow.ReadAsync(key, token));
                return 0;
            }

            await using var transaction = await database.Database.BeginTransactionAsync(token);
            switch (action)
            {
                case "start":
                    var input = JsonSerializer.Deserialize<ExportInput>(
                        await File.ReadAllTextAsync(args[2], token),
                        Json
                    ) ?? throw new JsonException("Input must not be null.");
                    Print(await workflow.StartAsync(key, input, token));
                    break;
                case "receive":
                    // Finite proof intake: a real transport must validate producer/admission and carry this metadata.
                    var row = await database
                        .Set<WorkflowInstanceRecord>()
                        .SingleAsync(
                            item => item.WorkflowType == "document-export" && item.Id == key.Id,
                            token
                        );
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
                            causationId: row.PendingCommandId!.Value.ToString("D")
                        );
                        await scope
                            .ServiceProvider.GetRequiredService<IInbox<DeploymentDatabase>>()
                            .ReceiveAsync(
                                transaction.GetDbTransaction(),
                                Subscription,
                                reply,
                                token
                            );
                    }

                    break;
                case "signal":
                    Print(await workflow.SignalAsync(key, new ApproveExport(), token));
                    break;
                default:
                    throw new ArgumentException(
                        "Use setup, start, receive, process, read or signal."
                    );
            }

            await database.SaveChangesAsync(token);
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
            .StartWith(
                (context, input) =>
                {
                    Console.WriteLine("METHOD start");
                    if (input.ExportId == Guid.Empty || input.Format != "pdf")
                        throw new InvalidDataException("Unsupported export input.");

                    return WorkflowTurn<ExportState>.Request(
                        new(input.ExportId, input.Format, "preparing"),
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
            )
            .OnReply<PreparedReply>(continuation, "export.prepared", replySchema, Prepared)
            .OnSignal<ApproveExport>("approve", (_, state, _) =>
            {
                Console.WriteLine("METHOD approve");
                return WorkflowTurn<ExportState>.Complete(state with { Phase = "ready" });
            })
            .Build();
    }

    private static WorkflowTurn<ExportState> Prepared(
        WorkflowContext context,
        ExportState state,
        PreparedReply reply
    )
    {
        Console.WriteLine("METHOD prepared");
        if (reply.ExportId != state.ExportId)
            throw new InvalidDataException("Outcome belongs to another export.");

        if (!reply.Succeeded)
            return WorkflowTurn<ExportState>.Complete(state with { Phase = "refused" });

        return WorkflowTurn<ExportState>.WaitForInput(
            state with
            {
                Phase = "awaiting-approval",
            },
            "approve"
        );
    }
}

internal sealed record ExportInput(
    [property: JsonRequired] Guid ExportId,
    [property: JsonRequired] string Format
);

internal sealed record PreparedReply(
    [property: JsonRequired] Guid ExportId,
    [property: JsonRequired] bool Succeeded
);

internal sealed record ApproveExport;

internal sealed record ExportState(
    [property: JsonRequired] Guid ExportId,
    [property: JsonRequired] string Format,
    [property: JsonRequired] string Phase
);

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

        await workflow.HandleReplyAsync(new(Guid.Parse(message.CorrelationId!)), message, token);
    }
}

// Only Main sets the cut, from its own environment; in-process commands never pause.
internal sealed record SaveCut(bool PauseAfterSave);

internal sealed class DeploymentDatabase(DbContextOptions<DeploymentDatabase> options, SaveCut cut)
    : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder) =>
        modelBuilder.ConfigureWorkflows("exports", "processes", "jsonb");

    public override async Task<int> SaveChangesAsync(
        bool acceptAllChangesOnSuccess,
        CancellationToken cancellationToken = default
    )
    {
        var result = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        if (cut.PauseAfterSave)
        {
            // Test cut after the handler's save, before the step marks the delivery processed and
            // the processing delegate commits.
            Console.WriteLine("TURN_SAVED_BEFORE_COMMIT");
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        }

        return result;
    }
}

// Keeps the type name of the latest failure Gloaming messaging logged, never its message.
internal sealed class RecordedFailureTypes : ILoggerProvider
{
    internal string? Last { get; private set; }

    public ILogger CreateLogger(string categoryName) => new Recorder(this, categoryName);

    public void Dispose() { }

    private sealed class Recorder(RecordedFailureTypes types, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) =>
            logLevel >= LogLevel.Error
            && category.StartsWith("Gloaming.Messaging.", StringComparison.Ordinal);

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter
        )
        {
            if (IsEnabled(logLevel) && exception is not null)
                types.Last = exception.GetType().Name;
        }
    }
}
