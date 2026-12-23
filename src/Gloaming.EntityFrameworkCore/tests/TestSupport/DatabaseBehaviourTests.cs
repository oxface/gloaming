using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EntityFrameworkCore.TestSupport;

// The save coordinator on a real database; each database suite derives it once. The rules that need
// no connection are proven in EntityFrameworkCore.Tests.
public abstract class DatabaseBehaviourTests(TestDatabase provider)
{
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

    private static async Task<int> SaveAsync(DbContext database, bool synchronous) =>
        synchronous ? database.SaveChanges() : await database.SaveChangesAsync(Token);
}
