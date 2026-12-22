using System.Data;
using Gloaming.EntityFrameworkCore.CapabilityAuthoring;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Gloaming.EntityFrameworkCore.TestSupport;

// The save coordinator, the participation transaction requirements and the stored reads on a real
// database; each database suite derives it once. The connection-free rules are proven with fakes
// in EntityFrameworkCore.Tests.
public abstract class DatabaseBehaviourTests(TestDatabase provider)
{
    private const string Mismatch =
        "An unchanged probe participant must already match stored values in the original transaction.";

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Capability_OnSave_SeesTheProposedRowBeforeItIsWritten(bool synchronous)
    {
        string connection = await ProbeDatabase.CreateAsync(provider, Token);
        var guard = new ProbeGuard();
        await using var capabilities = ProbeGuard.Register(guard);
        await using (var database = ProbeDatabase.Open(provider, connection, capabilities))
        {
            database.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "saved" });
            Assert.Equal(1, await SaveAsync(database, synchronous));
        }

        Assert.Equal(1, guard.Calls);
        Assert.Equal(["saved"], guard.Tracked);
        Assert.Equal(["saved"], await ProbeDatabase.NamesAsync(provider, connection, Token));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Save_RejectedByACapability_WritesNothingAndKeepsTheTransactionUsable(
        bool synchronous
    )
    {
        string connection = await ProbeDatabase.CreateAsync(provider, Token);
        var guard = new ProbeGuard();
        await using var capabilities = ProbeGuard.Register(guard);
        await using (var database = ProbeDatabase.Open(provider, connection, capabilities))
        {
            await using var transaction = await database.Database.BeginTransactionAsync(Token);
            database.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "kept" });
            await database.SaveChangesAsync(Token);
            guard.Refuse = true;
            database.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "refused" });
            Assert.Equal(
                "The probe guard refused the save.",
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        SaveAsync(database, synchronous)
                    )
                ).Message
            );
            Assert.Equal(
                ["kept"],
                await database
                    .Set<ProbeRow>()
                    .AsNoTracking()
                    .Select(row => row.Name)
                    .ToArrayAsync(Token)
            );
            await transaction.CommitAsync(Token);
        }

        Assert.Equal(["kept"], await ProbeDatabase.NamesAsync(provider, connection, Token));
    }

    // Begun through EF at ReadCommitted. SQLite has one isolation, and Microsoft.Data.Sqlite
    // reports a ReadCommitted request as Serializable, so NativeReadCommitted refuses it there.
    [Theory]
    [InlineData(ParticipationTransaction.Pinned)]
    [InlineData(ParticipationTransaction.Native)]
    [InlineData(ParticipationTransaction.NativeReadCommitted)]
    public async Task ActiveTransaction_BegunAtReadCommitted_MeetsTheRequirementsItsIsolationAllows(
        ParticipationTransaction requirement
    )
    {
        string connection = await ProbeDatabase.CreateAsync(provider, Token);
        await using var database = ProbeDatabase.Plain(provider, connection);
        Assert.Null(ParticipationTransactions.Current(database, requirement));
        await using var transaction = await database.Database.BeginTransactionAsync(
            IsolationLevel.ReadCommitted,
            Token
        );
        bool readCommitted =
            provider.ReportedIsolation(IsolationLevel.ReadCommitted)
            == IsolationLevel.ReadCommitted;
        Assert.Equal(
            readCommitted || requirement != ParticipationTransaction.NativeReadCommitted,
            ReferenceEquals(transaction, ParticipationTransactions.Current(database, requirement))
        );
    }

    // EF keeps its wrapper current when the native transaction ends underneath it. The check
    // rejects it through what the driver then reports: Npgsql refuses the isolation level of a
    // committed or rolled-back transaction and both members of a disposed one, and returns no
    // connection for a closed one; SqlClient and Microsoft.Data.Sqlite return no connection.
    [Theory]
    [InlineData("commit")]
    [InlineData("rollback")]
    [InlineData("dispose")]
    [InlineData("close")]
    public async Task NativelyEndedTransaction_StillCurrentInEf_MeetsNoRequirement(string ending)
    {
        string connection = await ProbeDatabase.CreateAsync(provider, Token);
        await using var database = ProbeDatabase.Plain(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var native = transaction.GetDbTransaction();
        switch (ending)
        {
            case "commit":
                await native.CommitAsync(Token);
                break;
            case "rollback":
                await native.RollbackAsync(Token);
                break;
            case "dispose":
                await native.DisposeAsync();
                break;
            default:
                await database.Database.GetDbConnection().CloseAsync();
                break;
        }

        Assert.Same(transaction, database.Database.CurrentTransaction);
        Assert.Equal(ExpectedReport(ending), Report(native));
        foreach (var requirement in Enum.GetValues<ParticipationTransaction>())
            Assert.Null(ParticipationTransactions.Current(database, requirement));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StoredParticipant_OnItsStoredRead_IsAcceptedOnlyIfTheSelectedValuesAreStored(
        bool keyAndGenerated
    )
    {
        string connection = await ProbeDatabase.CreateAsync(provider, Token);
        var read = keyAndGenerated ? StoredRead.KeyAndGenerated : StoredRead.AllColumns;
        await using var database = ProbeDatabase.Plain(provider, connection);
        await using var transaction = await database.Database.BeginTransactionAsync(Token);
        var saved = database.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "saved" });
        await database.SaveChangesAsync(Token);
        Assert.Equal(42, saved.Entity.Generated);
        StoredParticipant[] participant = [new(saved, Read: read)];
        StoredParticipants.Verify("probe", participant);
        await StoredParticipants.VerifyAsync("probe", participant, Token);

        // Accepted without a save: the database has no row.
        var accepted = database.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "accepted" });
        accepted.State = EntityState.Unchanged;
        Assert.Equal(
            Mismatch,
            (
                await Assert.ThrowsAsync<InvalidOperationException>(() =>
                    StoredParticipants.VerifyAsync("probe", [new(accepted, Read: read)], Token)
                )
            ).Message
        );

        // Saved, then undone by a savepoint rollback.
        await transaction.CreateSavepointAsync("before_undone", Token);
        var undone = database.Add(new ProbeRow { Id = Guid.NewGuid(), Name = "undone" });
        await database.SaveChangesAsync(Token);
        await transaction.RollbackToSavepointAsync("before_undone", Token);
        Assert.Equal(
            Mismatch,
            Assert
                .Throws<InvalidOperationException>(() =>
                    StoredParticipants.Verify("probe", [new(undone, Read: read)])
                )
                .Message
        );

        // Changed behind EF: only a read of every column sees a changed ordinary column.
        string rename =
            $"UPDATE {provider.Quote("probe_rows")} SET {provider.Quote("Name")} = 'renamed' WHERE {provider.Quote("Id")} = {{0}}";
        Assert.Equal(
            1,
            await database.Database.ExecuteSqlRawAsync(rename, [saved.Entity.Id], Token)
        );
        if (keyAndGenerated)
            await StoredParticipants.VerifyAsync("probe", participant, Token);
        else
            Assert.Equal(
                Mismatch,
                (
                    await Assert.ThrowsAsync<InvalidOperationException>(() =>
                        StoredParticipants.VerifyAsync("probe", participant, Token)
                    )
                ).Message
            );
    }

    private string ExpectedReport(string ending) =>
        (provider.Provider, ending) switch
        {
            (DatabaseProvider.PostgreSql, "dispose") => "refused",
            (DatabaseProvider.PostgreSql, "commit" or "rollback") => "isolation refused",
            _ => "no connection",
        };

    // How the driver reports a native transaction that no longer runs.
    private static string Report(System.Data.Common.DbTransaction native)
    {
        System.Data.Common.DbConnection? connection;
        try
        {
            connection = native.Connection;
        }
        catch (InvalidOperationException)
        {
            return "refused";
        }

        if (connection is null)
            return "no connection";

        try
        {
            _ = native.IsolationLevel;
            return "active";
        }
        catch (InvalidOperationException)
        {
            return "isolation refused";
        }
    }

    private static async Task<int> SaveAsync(DbContext database, bool synchronous) =>
        synchronous ? database.SaveChanges() : await database.SaveChangesAsync(Token);
}
