namespace Gloaming.Messaging.StorageBehaviour;

// A unique key that skips or replaces a second row, or ends the caller's transaction, where the
// stores expect the row to be refused. PostgreSQL has no such key, so its suite doesn't derive this
// class.
public abstract class DuplicateKeyVerificationBehaviour : TableVerificationSuite
{
    // The text with one of its unique keys changed that way, for each key and each way, and what
    // the difference names.
    protected abstract IEnumerable<(string Sql, string[] Names)> KeysThatDoNotRefuse(string sql);

    [Fact]
    public async Task UniqueKey_ThatDoesNotRefuseADuplicate_FailsVerificationByItsKindAndOption()
    {
        await using var harness = await HarnessAsync();
        foreach (var ddl in harness.Texts)
        {
            int count = KeysThatDoNotRefuse(ddl.Create(harness.NewTables(ddl))).Count();
            Assert.NotEqual(0, count);
            for (int index = 0; index < count; index++)
            {
                var tables = harness.NewTables(ddl);
                var (sql, names) = KeysThatDoNotRefuse(ddl.Create(tables)).ElementAt(index);

                AssertNamed(
                    [Assert.Single(await harness.DifferencesAsync(ddl, tables, sql))],
                    names
                );
            }
        }
    }
}
