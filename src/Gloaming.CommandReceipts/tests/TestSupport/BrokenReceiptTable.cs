namespace Gloaming.CommandReceipts.TestSupport;

/// <summary>One way in which a live receipt table can differ from the store's DDL: the DDL with one
/// text replaced, and a statement to run after it.</summary>
/// <param name="Text">What to replace in the DDL; empty for a statement alone.</param>
/// <param name="Replacement">What to write instead.</param>
/// <param name="Names">What the one reported difference names.</param>
public sealed record BrokenReceiptTable(string Text, string Replacement, params string[] Names)
{
    /// <summary>Runs after the table is created; empty for none.</summary>
    public string Statement { get; init; } = "";

    /// <summary>The SQL that creates the broken table.</summary>
    public string Apply(string ddl)
    {
        string changed =
            Text.Length == 0 ? ddl : ddl.Replace(Text, Replacement, StringComparison.Ordinal);
        return Statement.Length == 0 ? changed : $"{changed}\n{Statement}";
    }
}
