using Gloaming.Tenancy.EntityFrameworkCore;
using Gloaming.Tests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;

namespace Gloaming.Tenancy.Postgres.Tests;

// What a save compares with the tenant before PostgreSQL does. A refusal of PostgreSQL reaches the
// caller as DbUpdateException, so InvalidOperationException tells that the save sent nothing.
public sealed class SavedKeyTests(PostgreSqlFixture postgres)
{
    private const string Alpha = "6f9619ff-8b86-d011-b42d-00c04fc964ff";
    private static readonly Guid AlphaId = Guid.Parse(Alpha);

    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF", false)]
    [InlineData("6f9619ff-8b86-d011-b42d-00c04fc964ff ", true)]
    [InlineData("", false)]
    [InlineData(null, true)]
    public async Task AddedText_OtherThanTheTenantsText_IsRefusedByTheSave(
        string? key,
        bool synchronous
    )
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        operation.Database.Add(new KeyedText { TenantKey = key });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(synchronous, Token)
        );
    }

    // A later row of a save is compared too, and the corrected rows can be saved in the same
    // transaction.
    [Fact]
    public async Task RefusedSave_AfterTheKeyWasCorrected_StoresAllRows()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        var wrong = new KeyedText { TenantKey = "beta" };
        operation.Database.AddRange(new KeyedText { TenantKey = Alpha }, wrong);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(false, Token)
        );

        wrong.TenantKey = Alpha;

        Assert.Equal(2, await operation.SaveAsync(false, Token));
    }

    // PostgreSQL reads each of these as the same uuid.
    [Theory]
    [InlineData(Alpha)]
    [InlineData("6F9619FF-8B86-D011-B42D-00C04FC964FF")]
    [InlineData("6f9619ff8b86d011b42d00c04fc964ff")]
    [InlineData("{6f9619ff-8b86-d011-b42d-00c04fc964ff}")]
    [InlineData("6f96-19ff-8b86-d011-b42d-00c0-4fc9-64ff")]
    public async Task AddedUuid_EqualToAnySpellingOfTheTenant_IsSaved(string tenant)
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof, tenant);
        operation.Database.Add(new KeyedUuid { TenantId = AlphaId });

        Assert.Equal(1, await operation.SaveAsync(false, Token));
    }

    [Theory]
    [InlineData("0b1d6c1e-5c49-4f43-9b47-2a8f1f7e2c10")]
    [InlineData(null)]
    public async Task AddedUuid_OtherThanTheTenant_IsRefusedByTheSave(string? key)
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        operation.Database.Add(new KeyedUuid { TenantId = key is null ? null : Guid.Parse(key) });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(false, Token)
        );
    }

    // EF leaves the column out of the insert, so there is no value to compare yet. A key has a
    // temporary value meanwhile.
    [Fact]
    public async Task AddedRow_WhoseKeyTheDatabaseSupplies_IsSaved()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        var row = new KeyedDefault();
        var partitioned = new KeyedPartition();
        var uuid = new KeyedUuidDefault();
        var backed = new KeyedBacked();
        var sentinel = new KeyedSentinel();
        operation.Database.AddRange(row, partitioned, uuid, backed, sentinel);

        Assert.Equal(5, await operation.SaveAsync(false, Token));

        Assert.Equal(
            (Alpha, Alpha, Alpha),
            (row.TenantKey, partitioned.TenantKey, sentinel.TenantKey)
        );
        Assert.Equal((AlphaId, AlphaId), (uuid.TenantId, backed.TenantId));
    }

    // Neither is the value that EF takes for one that was not set, so the insert contains it.
    [Theory]
    [InlineData(typeof(KeyedUuidDefault))]
    [InlineData(typeof(KeyedSentinel))]
    public async Task AddedRow_WithAnEmptyKeyThatTheInsertContains_IsRefusedByTheSave(Type row)
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        operation.Database.Add(
            row == typeof(KeyedSentinel)
                ? new KeyedSentinel { TenantKey = null }
                : new KeyedUuidDefault { TenantId = Guid.Empty }
        );

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(false, Token)
        );
    }

    [Fact]
    public async Task AddedRow_WhoseKeyAnEarlierInterceptorSets_IsSaved()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await KeyedOperation.BeginAsync(
            proof.Runtime,
            Alpha,
            Token,
            new KeySetter()
        );
        operation.Database.Add(new KeyedText());

        Assert.Equal(1, await operation.SaveAsync(false, Token));
    }

    [Fact]
    public async Task AddedRow_WithAnotherKeyInsteadOfTheDefault_IsRefusedByTheSave()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        operation.Database.Add(new KeyedDefault { TenantKey = "beta" });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(false, Token)
        );
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChangedRow_MovedToAnotherTenant_IsRefusedByTheSave(bool synchronous)
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        var row = new KeyedText { TenantKey = Alpha };
        operation.Database.Add(row);
        await operation.SaveAsync(synchronous, Token);

        row.TenantKey = "beta";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(synchronous, Token)
        );
    }

    // The update names the row by its ID alone and doesn't write the key, so PostgreSQL compares
    // the stored key and accepts it.
    [Fact]
    public async Task ChangedRow_AttachedWithoutItsKey_IsSaved()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        var stored = new KeyedText { TenantKey = Alpha };
        operation.Database.Add(stored);
        await operation.SaveAsync(false, Token);
        operation.Database.ChangeTracker.Clear();

        var attached = operation.Database.Attach(new KeyedText { Id = stored.Id });
        attached.Property(row => row.Body).CurrentValue = "changed";

        Assert.Equal(1, await operation.SaveAsync(false, Token));
        Assert.Equal(Alpha, (await attached.GetDatabaseValuesAsync(Token))?["TenantKey"]);
    }

    [Fact]
    public async Task ChangedRow_WhosePrimaryKeyHoldsAnotherTenant_IsRefusedByTheSave()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        operation
            .Database.Attach(new KeyedPartition { TenantKey = "beta" })
            .Property(row => row.Body)
            .CurrentValue = "changed";

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            operation.SaveAsync(false, Token)
        );
    }

    // A delete writes no key. PostgreSQL hides the row, and EF reports that it found none.
    [Fact]
    public async Task DeletedRow_WhosePrimaryKeyHoldsAnotherTenant_IsNotFound()
    {
        await using var proof = await KeyedDatabase.CreateProofAsync(postgres, Token);
        await using var operation = await BeginAsync(proof);
        operation.Database.Remove(new KeyedPartition { TenantKey = "beta" });

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            operation.SaveAsync(false, Token)
        );
    }

    // The ownership guard keeps its own exception, also when row security is registered before it.
    [Fact]
    public async Task OwnedRow_OfAnotherTenant_IsRefusedByTheOwnershipGuard()
    {
        await using var proof = await LedgerDatabase.CreateProofAsync(postgres, Token);
        await using var operation = new LedgerOperation(
            proof.Runtime,
            LedgerDatabase.Alpha.ToString("D")
        );
        await operation.Database.Database.BeginTransactionAsync(Token);
        operation.Database.Entries.Add(new LedgerEntry { Owner = LedgerDatabase.Beta });

        var refusal = await Assert.ThrowsAsync<TenantOwnershipException>(() =>
            operation.Database.SaveChangesAsync(Token)
        );

        Assert.Equal(TenantOwnershipFailure.ForeignOwner, refusal.Reason);
    }

    private static Task<KeyedOperation> BeginAsync(ProofDatabase proof, string tenant = Alpha) =>
        KeyedOperation.BeginAsync(proof.Runtime, tenant, Token);

    private sealed class KeySetter : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData,
            InterceptionResult<int> result,
            CancellationToken cancellationToken = default
        )
        {
            foreach (var entry in eventData.Context!.ChangeTracker.Entries<KeyedText>())
                entry.Entity.TenantKey = Alpha;

            return ValueTask.FromResult(result);
        }
    }
}
