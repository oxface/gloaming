using System.Data.Common;
using Gloaming.Messaging.TestSupport;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using static Gloaming.Messaging.InboxPostgres.Tests.InboxProof;

namespace Gloaming.Messaging.InboxPostgres.Tests;

// The inbox roles under a tenant policy that reads the transaction's own setting, each login with
// the grants docs/inbox-recovery.md names. Another tenant's delivery is always due first, so an
// operation that saw it would take it.
public sealed class RowSecurityTests(PostgreSqlFixture postgres)
{
    private const string ProcessorGrants = """
        GRANT SELECT, UPDATE(processed_at, available_at, revision, failure_count, failures_since_redrive,
            last_failed_at, last_failure_code, dead_lettered_at) ON receiver.inbox TO proof_role;
        GRANT INSERT ON receiver.handled, receiver.outbox TO proof_role;
        """;

    private const string OperatorGrants = """
        GRANT SELECT, UPDATE(available_at, revision, dead_lettered_at, failures_since_redrive,
            redrive_count, last_redriven_at) ON receiver.inbox TO proof_role;
        """;

    private const string DiscardGrants = """
        GRANT SELECT(subscription_key, producer_key, message_id, receipt_id, revision, processed_at,
            dead_lettered_at, tenant_key), DELETE ON receiver.inbox TO proof_role;
        """;

    [Fact]
    public async Task ProcessingStep_UnderTenantRowSecurity_CompletesOnlyItsTenantsDelivery()
    {
        var (connection, runtime, foreign, own) = await CreateAsync(ProcessorGrants);
        await using var provider = TenantProvider(runtime, "alpha");

        Assert.Equal(new InboxProcessingResult(1, 0), await ProcessAsync(provider));
        Assert.Equal(new InboxProcessingResult(0, 0), await ProcessAsync(provider));

        Assert.NotNull((await FailureRecoveryTests.ReadAsync(connection, own)).ProcessedAt);
        await AssertUntouchedAsync(connection, foreign);
        await using var owner = Context(connection);
        Assert.Equal(own, (await owner.Set<HandledItem>().SingleAsync(Token)).Id);
    }

    [Fact]
    public async Task ProcessingStep_UnderRowSecurityWithoutATenantSetting_FindsNoWork()
    {
        var (connection, runtime, foreign, own) = await CreateAsync(ProcessorGrants);
        await using var provider = TenantProvider(runtime, tenant: null);

        Assert.Equal(new InboxProcessingResult(0, 0), await ProcessAsync(provider));

        await AssertUntouchedAsync(connection, foreign);
        await AssertUntouchedAsync(connection, own);
    }

    // The step rolls back to its savepoint before it records the failure, and the tenant setting
    // made before the savepoint survives that.
    [Fact]
    public async Task HandlerFailure_UnderTenantRowSecurity_IsRecordedAndThenDeadLettered()
    {
        var (connection, runtime, foreign, own) = await CreateAsync(ProcessorGrants);
        var failure = new IOException("handler failed after its writes");
        var policy = new FailureScenario();
        var decide = policy.Decide;
        var causes = new List<Exception>();
        policy.Decide = attempt =>
        {
            causes.Add(attempt.Exception);
            return decide(attempt);
        };
        await using var provider = TenantProvider(runtime, "alpha", SaveThenFail(failure), policy);

        Assert.Equal(new InboxProcessingResult(0, 1), await ProcessAsync(provider));
        var retried = await FailureRecoveryTests.ReadAsync(connection, own);
        Assert.Equal((1L, "temporary"), (retried.FailureCount, retried.LastFailureCode));
        Assert.Null(retried.DeadLetteredAt);

        await ReadyAsync(connection);
        Assert.Equal(new InboxProcessingResult(0, 1), await ProcessAsync(provider));
        Assert.Equal(new InboxProcessingResult(0, 0), await ProcessAsync(provider));

        // The handler's own failure both times, not a denied write.
        Assert.Equal([failure, failure], causes);
        var stopped = await FailureRecoveryTests.ReadAsync(connection, own);
        Assert.Equal((2L, "review"), (stopped.FailureCount, stopped.LastFailureCode));
        Assert.NotNull(stopped.DeadLetteredAt);
        await AssertUntouchedAsync(connection, foreign);
        await using var owner = Context(connection);
        Assert.Empty(await owner.Set<HandledItem>().ToArrayAsync(Token));
        Assert.Empty(await owner.Set<OutboxRow>().ToArrayAsync(Token));
    }

    [Fact]
    public async Task InboxDeadLetters_UnderTenantRowSecurity_AreInspectedAndRedrivenOnlyForTheirTenant()
    {
        var (connection, runtime, foreign, own) = await CreateAsync(OperatorGrants);
        await SqlAsync(
            connection,
            "UPDATE receiver.inbox SET revision = 1, failure_count = 1, failures_since_redrive = 1, last_failed_at = clock_timestamp(), last_failure_code = 'review', dead_lettered_at = clock_timestamp()"
        );
        await using var provider = TenantProvider(runtime, "alpha");
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();

        var listed = Assert.Single(
            (await letters.ListAsync("render", "exports", new(), Token)).Items
        );
        Assert.Equal(own, listed.MessageId);
        Assert.NotNull(await letters.GetAsync("render", "exports", own, Token));
        Assert.Null(await letters.GetAsync("render", "exports", foreign, Token));

        Assert.Equal(DeadLetterRedriveResult.NotApplied, await RedriveAsync(foreign));
        Assert.Equal(DeadLetterRedriveResult.Redriven, await RedriveAsync(own));

        var redriven = await FailureRecoveryTests.ReadAsync(connection, own);
        Assert.Null(redriven.DeadLetteredAt);
        Assert.Equal(1, redriven.RedriveCount);
        var hidden = await FailureRecoveryTests.ReadAsync(connection, foreign);
        Assert.NotNull(hidden.DeadLetteredAt);
        Assert.Equal((1L, 0L), (hidden.Revision, hidden.RedriveCount));

        // The owner reads the receipt and revision, so only the policy can refuse the other tenant.
        async Task<DeadLetterRedriveResult> RedriveAsync(Guid messageId)
        {
            var row = await FailureRecoveryTests.ReadAsync(connection, messageId);
            return await letters.RedriveAsync(
                "render",
                "exports",
                messageId,
                row.ReceiptId,
                row.Revision,
                Token
            );
        }
    }

    [Fact]
    public async Task InboxDiscard_UnderTenantRowSecurity_DeletesOnlyItsTenantsDeadLetter()
    {
        var (connection, runtime, foreign, own) = await CreateAsync(DiscardGrants);
        await SqlAsync(
            connection,
            "UPDATE receiver.inbox SET revision = 1, failure_count = 1, failures_since_redrive = 1, last_failed_at = clock_timestamp(), last_failure_code = 'review', dead_lettered_at = clock_timestamp()"
        );
        await using var provider = TenantProvider(runtime, "alpha");
        await using var scope = provider.CreateAsyncScope();
        var letters = scope.ServiceProvider.InboxDeadLetters<InboxConsumer>();

        Assert.Equal(DeadLetterDiscardResult.NotApplied, await DiscardAsync(foreign));
        Assert.Equal(DeadLetterDiscardResult.Discarded, await DiscardAsync(own));

        await using var owner = Context(connection);
        Assert.Equal(foreign, (await owner.Set<InboxRow>().SingleAsync(Token)).MessageId);

        // The owner reads the receipt and revision, so only the policy can refuse the other tenant.
        async Task<DeadLetterDiscardResult> DiscardAsync(Guid messageId)
        {
            var row = await FailureRecoveryTests.ReadAsync(connection, messageId);
            return await letters.DiscardAsync(
                "render",
                "exports",
                messageId,
                row.ReceiptId,
                row.Revision,
                Token
            );
        }
    }

    // One delivery of tenant beta, then one of tenant alpha, and a login with the grants.
    private async Task<(string Owner, string Runtime, Guid Foreign, Guid Own)> CreateAsync(
        string grants
    )
    {
        string connection = await DatabaseAsync(postgres);
        var foreign = Message();
        var own = Message();
        await using (var intake = Provider(connection))
        {
            await ReceiveAsync(intake, foreign);
            await ReceiveAsync(intake, own);
        }

        string role = "inbox_tenant_" + Guid.NewGuid().ToString("N");
        await SqlAsync(
            connection,
            $"""
            UPDATE receiver.inbox SET tenant_key = 'beta' WHERE message_id = '{foreign.MessageId}';
            CREATE ROLE "{role}" LOGIN PASSWORD 'proof' NOSUPERUSER NOBYPASSRLS;
            GRANT USAGE ON SCHEMA receiver TO "{role}";
            {grants.Replace("proof_role", $"\"{role}\"", StringComparison.Ordinal)}
            ALTER TABLE receiver.inbox ENABLE ROW LEVEL SECURITY;
            CREATE POLICY tenant ON receiver.inbox
                USING (tenant_key = current_setting('consumer.tenant_key', true));
            """
        );
        return (connection, RoleConnection(connection, role), foreign.MessageId, own.MessageId);
    }

    private static ServiceProvider TenantProvider(
        string runtime,
        string? tenant,
        Func<InboxConsumer, IncomingMessage, CancellationToken, Task>? handler = null,
        FailureScenario? policy = null
    ) =>
        FailureRecoveryTests.RecoveryProvider(
            runtime,
            new HandlerScenario { OnHandle = handler },
            policy,
            tenant is null ? null : new TenantTransactions(tenant)
        );

    private static async Task AssertUntouchedAsync(string connection, Guid messageId)
    {
        var row = await FailureRecoveryTests.ReadAsync(connection, messageId);
        Assert.Null(row.ProcessedAt);
        Assert.Equal((0L, 0L), (row.Revision, row.FailureCount));
    }

    // Sets the tenant for each transaction EF begins and only for it, as a tenant row security
    // interceptor does.
    private sealed class TenantTransactions(string tenant) : DbTransactionInterceptor
    {
        public override async ValueTask<DbTransaction> TransactionStartedAsync(
            DbConnection connection,
            TransactionEndEventData eventData,
            DbTransaction result,
            CancellationToken cancellationToken = default
        )
        {
            await using var command = connection.CreateCommand();
            command.Transaction = result;
            command.CommandText = $"SELECT set_config('consumer.tenant_key', '{tenant}', true)";
            await command.ExecuteNonQueryAsync(cancellationToken);
            return result;
        }
    }
}
