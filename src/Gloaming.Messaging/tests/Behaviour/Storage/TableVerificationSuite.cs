namespace Gloaming.Messaging.StorageBehaviour;

// What the classes about every database's Verify… methods have in common. The scenarios break the
// DDL text itself, one line at a time, so a column, key, check or index that a later version adds
// is covered without a change here. Each scenario runs all its tables on one connection, so a
// temporary table left behind would fail the next one.
public abstract class TableVerificationSuite
{
    protected abstract Task<TableVerificationHarness> HarnessAsync();

    // One difference names everything its reader must act on.
    protected static void AssertNamed(IEnumerable<string> differences, params string[] names) =>
        Assert.Contains(differences, difference =>
            names.All(name => difference.Contains(name, StringComparison.Ordinal))
        );
}
