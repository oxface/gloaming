using System.Data.Common;

namespace Gloaming.CommandReceipts.Behaviour;

/// <summary>The consumer that the receipt behaviours share: a fresh database for each test, one
/// operation that acquires, writes an effect and retains, and the committed counts.</summary>
public abstract class ReceiptProof(ReceiptHarness harness) : IAsyncLifetime
{
    /// <summary>The table each executed business decision writes one row to.</summary>
    protected const string Effects = "effects";

    /// <summary>The database suite's harness.</summary>
    protected ReceiptHarness H { get; } = harness;

    /// <summary>The running test's cancellation token.</summary>
    protected static CancellationToken Token => TestContext.Current.CancellationToken;

    /// <inheritdoc />
    public async ValueTask InitializeAsync() => await H.CreateDatabaseAsync(Token);

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        GC.SuppressFinalize(this);
        return H.DisposeAsync();
    }

    /// <summary>A new key in one scope and operation.</summary>
    protected static CommandReceiptKey Key() => new("tenant-a", "publish", Guid.NewGuid());

    /// <summary>One consumer operation in its own transaction: acquire, then replay the
    /// retained result or write one effect and retain <paramref name="result"/>. Returns the
    /// retained result, or null when it executed.</summary>
    protected async Task<CommandReceiptContent?> ExecuteAsync(
        CommandReceiptKey key,
        string input,
        CommandReceiptContent result
    )
    {
        await using var connection = await H.OpenAsync(Token);
        await using var transaction = await H.BeginAsync(connection, Token);
        var retained = await H.Receipts.AcquireAsync(transaction, key, input, Token);
        if (retained is null)
        {
            await InsertEffectAsync(transaction);
            await H.Receipts.RetainAsync(transaction, key, input, result, Token);
        }

        await transaction.CommitAsync(Token);
        return retained;
    }

    /// <summary>Writes one business effect on the caller's transaction.</summary>
    protected static async Task InsertEffectAsync(DbTransaction transaction)
    {
        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = $"INSERT INTO {Effects} (id) VALUES (@id)";
        var id = command.CreateParameter();
        id.ParameterName = "id";
        id.Value = Guid.NewGuid().ToString("D");
        command.Parameters.Add(id);
        await command.ExecuteNonQueryAsync(Token);
    }

    /// <summary>Asserts the committed effect and receipt counts.</summary>
    protected async Task AssertCountsAsync(long expected)
    {
        Assert.Equal(expected, await CountAsync(Effects));
        Assert.Equal(expected, await CountAsync(H.ReceiptTable));
    }

    /// <summary>Counts a table's committed rows from a new connection.</summary>
    protected async Task<long> CountAsync(string table)
    {
        await using var connection = await H.OpenAsync(Token);
        await using var command = connection.CreateCommand();
        command.CommandText = $"SELECT COUNT(*) FROM {table}";
        return Convert.ToInt64(
            await command.ExecuteScalarAsync(Token),
            System.Globalization.CultureInfo.InvariantCulture
        );
    }
}
