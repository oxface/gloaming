using System.Globalization;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>Each statement of a store call by itself, which the database fails after the caller
/// cancelled.</summary>
/// <param name="harness">The database's harness.</param>
/// <param name="statements">How many statements each operation runs.</param>
/// <param name="begins">How many of a verification's statements begin its transaction. A failure
/// there means that the connection isn't fit for a verification, which says so.</param>
public abstract class CancelledStatementBehaviour(
    ReceiptHarness harness,
    IReadOnlyDictionary<string, int> statements,
    int begins
) : IAsyncLifetime
{
    private static readonly CommandReceiptKey Key = new("tenant", "issue", Guid.NewGuid());

    /// <summary>The operations of <c>statements</c>.</summary>
    public static TheoryData<string> Operations { get; } = new("acquire", "retain", "verify");

    /// <summary>The test's own token.</summary>
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <summary>Opens a session to the harness's database that fails a chosen statement.</summary>
    protected abstract Task<FailingSession> OpenFailingAsync();

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await harness.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return harness.DisposeAsync();
    }

    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_CancelledAsAStatementFails_ThrowsTheCallersCancellationAndWritesNothing(
        string operation
    )
    {
        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync();
            using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

            var thrown = await FailAtAsync(session, operation, statement, caller);

            string at = $"{operation}, statement {statement}: {thrown}";
            Assert.True(thrown?.GetType() == typeof(OperationCanceledException), at);
            var cancelled = (OperationCanceledException)thrown;
            Assert.True(caller.Token == cancelled.CancellationToken, at);
            Assert.True(session.Caused(cancelled.InnerException), at);
        }

        // At most a verification's rollback follows, which ignores the token. A statement that the count
        // leaves out would end with the cancellation.
        await using var last = await OpenFailingAsync();
        using var late = CancellationTokenSource.CreateLinkedTokenSource(Token);
        var end = await FailAtAsync(last, operation, statements[operation] + 1, late);
        Assert.False(end is OperationCanceledException, end?.ToString());

        Assert.Equal(0, await ReceiptsAsync());
    }

    // A lock timeout is a DbException too, and a caller who did not cancel must see it.
    [Theory]
    [MemberData(nameof(Operations))]
    public async Task Operation_FailingAtAStatementWithoutCancellation_ThrowsTheDriversException(
        string operation
    )
    {
        for (int statement = 1; statement <= statements[operation]; statement++)
        {
            await using var session = await OpenFailingAsync();

            var thrown = await FailAtAsync(session, operation, statement, caller: null);

            if (operation == "verify" && statement <= begins)
                thrown = Assert.IsType<InvalidOperationException>(thrown).InnerException;
            Assert.True(session.Caused(thrown), $"{operation}, statement {statement}: {thrown}");
        }
    }

    private async Task<Exception?> FailAtAsync(
        FailingSession session,
        string operation,
        int statement,
        CancellationTokenSource? caller
    )
    {
        var token = caller?.Token ?? Token;
        if (operation == "verify")
        {
            session.FailAt(statement, caller);
            return await Record.ExceptionAsync(() =>
                harness.VerifyTableAsync(session.Connection, token)
            );
        }

        await using var transaction = await session.BeginAsync(Token);
        session.FailAt(statement, caller);
        var thrown = await Record.ExceptionAsync(() =>
            operation == "retain"
                ? harness.Receipts.RetainAsync(transaction, Key, "input", new(1, "result"), token)
                : harness.Receipts.AcquireAsync(transaction, Key, "input", token)
        );
        // The rollback runs.
        session.FailAt(0, caller: null);
        return thrown;
    }

    private async Task<int> ReceiptsAsync()
    {
        await using var connection = await harness.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT count(*) FROM {harness.ReceiptTable}";
        return Convert.ToInt32(
            await command.ExecuteScalarAsync(Token),
            CultureInfo.InvariantCulture
        );
    }
}
