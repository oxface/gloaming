using System.Data.Common;
using System.Diagnostics;
using Gloaming.Tenancy.EntityFrameworkCore.Postgres;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Gloaming.Tenancy.Postgres.Tests;

// What a verification throws when the reader of one of its reads can't be closed. The reads run on the
// real database. A verification takes only an NpgsqlConnection, so the failure comes from Npgsql's
// tracing, which calls back at the end of the reader's disposal.
public sealed class ReaderCancellationTests(PostgreSqlFixture postgres)
{
    private static readonly CancelledNpgsql Driver = new();

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The number is that of the read's statement in the verification of one table.
    public static TheoryData<string, int> Reads { get; } =
        new()
        {
            { "login", 2 },
            { "relation", 3 },
            { "policies", 4 },
            { "expected policies", 5 },
            { "lane", 1 },
        };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_WhoseReaderFailsToCloseAfterTheCallerCancelled_ThrowsTheCallersCancellation(
        string read,
        int statement
    )
    {
        var failure = Driver.Create("failed command");
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var thrown = await VerifyAsync(read, statement, failure, caller, caller.Token);

        var cancelled = Assert.IsType<OperationCanceledException>(thrown);
        Assert.Equal(caller.Token, cancelled.CancellationToken);
        Assert.Same(failure, cancelled.InnerException);
    }

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task Read_WhoseReaderFailsToCloseWithoutCancellation_ThrowsTheDriversException(
        string read,
        int statement
    )
    {
        var failure = Driver.Create("failed command");

        Assert.Same(failure, await VerifyAsync(read, statement, failure, caller: null, Token));
    }

    // The read of the login refuses one that can't create the probe tables.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Read_WhoseReaderFailsToCloseToo_ThrowsTheFailureOfTheRead(bool cancelled)
    {
        using var caller = CancellationTokenSource.CreateLinkedTokenSource(Token);

        var thrown = await VerifyAsync(
            "login",
            statement: 2,
            Driver.Create("failed command"),
            cancelled ? caller : null,
            caller.Token,
            temporary: false
        );

        Assert.Contains(
            "TEMPORARY",
            Assert.IsType<InvalidOperationException>(thrown).Message,
            StringComparison.Ordinal
        );
    }

    private async Task<Exception?> VerifyAsync(
        string read,
        int statement,
        Exception failure,
        CancellationTokenSource? caller,
        CancellationToken token,
        bool temporary = true
    )
    {
        await using var proof = await JournalDatabase.CreateProofAsync(postgres, Token);
        if (!temporary)
            await proof.AdminSqlAsync(
                $"REVOKE TEMPORARY ON DATABASE {new NpgsqlConnectionStringBuilder(proof.Admin).Database} FROM PUBLIC",
                Token
            );

        using var tenancy = new TenantContextAccessor();
        await using var model = new JournalDatabase(
            new DbContextOptionsBuilder<JournalDatabase>().UseNpgsql(proof.Runtime).Options,
            tenancy
        );
        await using var closing = new FailingClose(proof.Runtime, statement, failure, caller);
        await using var connection = await closing.OpenAsync(Token);
        var thrown = await Record.ExceptionAsync(() =>
            read == "lane"
                ? TenantRls.VerifyLaneAsync(connection, "exempt_lane", token)
                : TenantRls.VerifyAsync(model, connection, token)
        );

        Assert.True(closing.Reached);
        return thrown;
    }

    // Cancels the caller, if there is one, and throws the failure as the reader of the statement with
    // this number has been closed. Every other statement succeeds.
    private sealed class FailingClose : IAsyncDisposable
    {
        private readonly NpgsqlDataSource _source;
        private readonly ActivityListener _listener;
        private int _statement;
        private Activity? _failing;

        public FailingClose(
            string connection,
            int statement,
            Exception failure,
            CancellationTokenSource? caller
        )
        {
            _statement = statement;
            var builder = new NpgsqlDataSourceBuilder(connection);
            builder.ConfigureTracing(tracing =>
                tracing.ConfigureCommandEnrichmentCallback(
                    (activity, _) =>
                    {
                        if (--_statement == 0)
                            _failing = activity;
                    }
                )
            );
            _source = builder.Build();
            // The listener hears every connection of the process.
            _listener = new()
            {
                ShouldListenTo = activities => activities.Name == "Npgsql",
                Sample = (ref ActivityCreationOptions<ActivityContext> _) =>
                    ActivitySamplingResult.AllData,
                ActivityStopped = activity =>
                {
                    if (activity != _failing)
                        return;

                    Reached = true;
                    caller?.Cancel();
                    throw failure;
                },
            };
            ActivitySource.AddActivityListener(_listener);
        }

        public bool Reached { get; private set; }

        public async Task<DbConnection> OpenAsync(CancellationToken cancellationToken) =>
            await _source.OpenConnectionAsync(cancellationToken);

        public async ValueTask DisposeAsync()
        {
            _listener.Dispose();
            await _source.DisposeAsync();
        }
    }
}
