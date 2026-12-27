using System.Data.Common;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.StorageBehaviour;

// A name that the database would cut or refuse. PostgreSQL cuts it silently, so two configured
// tables could be one. The suite supplies the longest name its database keeps whole and one that is
// too long by the least possible. Nobody opens a connection here. SQLite has no limit, so its suite
// doesn't derive this class.
public abstract class IdentifierLimitBehaviour(
    StorageRegistrations package,
    IReadOnlyList<VerifiedDdl> texts,
    DbConnection unopened,
    string longest,
    string tooLong
)
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    // The constructors that take a table.
    protected abstract IReadOnlyList<Func<StorageTable, object>> Stores { get; }

    // The static operations that take a table, on a transaction that throws when it is used.
    protected abstract IReadOnlyList<Func<StorageTable, Task>> Operations { get; }

    [Fact]
    public void TableName_AtTheIdentifierLimit_IsAdmittedAndKeptWhole()
    {
        var table = new StorageTable(longest, longest);
        foreach (var text in texts)
            Assert.Contains(
                longest,
                text.Create([table, new(longest, "other")]),
                StringComparison.Ordinal
            );
        Assert.All(Stores, create => Assert.NotNull(create(table)));
        Assert.All(
            package.Calls<Billing>(role => role == "sets" ? new("billing", role) : table),
            each => each.Register(new ServiceCollection())
        );
    }

    [Fact]
    public async Task SchemaOrTableName_OneOverTheIdentifierLimit_IsRejectedBeforeConnecting()
    {
        foreach (
            var refused in new StorageTable[] { new(tooLong, "billing"), new("billing", tooLong) }
        )
        {
            foreach (var text in texts)
                for (int position = 0; position < text.Tables; position++)
                {
                    StorageTable[] tables = [new("billing", "first"), new("billing", "second")];
                    tables[position] = refused;

                    Assert.Throws<ArgumentException>("table", () => text.Create(tables));
                    await Assert.ThrowsAsync<ArgumentException>("table", () =>
                        text.Verify(unopened, tables, Token)
                    );
                }

            Assert.All(Stores, create =>
                Assert.Throws<ArgumentException>("table", () => create(refused))
            );
            foreach (var operation in Operations)
                await Assert.ThrowsAsync<ArgumentException>("table", () => operation(refused));

            AssertRegistrationsRefuse(refused);
        }
    }

    // Each registration method, for each of its tables.
    private void AssertRegistrationsRefuse(StorageTable refused)
    {
        HashSet<string> roles = [];
        _ = package.Calls<Billing>(role =>
        {
            roles.Add(role);
            return new("billing", role);
        });
        HashSet<string> refusing = [];
        foreach (string role in roles)
        foreach (
            var registration in package
                .Calls<Billing>(each => each == role ? refused : new("billing", each))
                .Where(each =>
                    each.Tables.Any(table =>
                        table.EndsWith($" {refused}", StringComparison.Ordinal)
                    )
                )
        )
        {
            var services = new ServiceCollection();
            Assert.Throws<ArgumentException>("table", () => registration.Register(services));
            Assert.Empty(services);
            refusing.Add(registration.Method);
        }

        Assert.Equal(package.Calls<Billing>("billing").Count, refusing.Count);
    }

    protected sealed class Billing;
}
