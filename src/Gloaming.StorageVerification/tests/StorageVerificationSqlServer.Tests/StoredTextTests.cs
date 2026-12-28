namespace Gloaming.StorageVerification.SqlServer.Tests;

// The server compares a name with the expected columns, so here a lookup stands in for its answer.
// SQL Server stores no text outside the form that the package reads, so only these tests give it one.
public sealed class StoredTextTests
{
    // The server's answer for each name that one of the texts below has.
    private static readonly ILookup<string, string> Columns = new[]
    {
        ("STATE", "state"),
        ("state ", "state"),
        ("A]B", "a]b"),
        ("x][STATE", "x][state"),
        ("é", "e"),
        ("é", "é"),
    }.ToLookup(pair => pair.Item1, pair => pair.Item2);

    [Theory]
    [InlineData("([STATE]>(0) AND [state ]<(5))", "([state]>(0) AND [state]<(5))")]
    [InlineData("([A]]B]>(0) AND [STATE]>(0))", "([a]]b]>(0) AND [state]>(0))")]
    [InlineData("([x]][STATE]>(0))", "([x]][state]>(0))")]
    public void Name_EqualToOneColumn_IsWrittenAsTheColumn(string text, string expected) =>
        Assert.Equal(expected, StoredText.Respell(text, Columns));

    [Theory]
    [InlineData("([STATE]<>N'[STATE]')", "([state]<>N'[STATE]')")]
    [InlineData("([STATE]<>'it''s [STATE]')", "([state]<>'it''s [STATE]')")]
    [InlineData("([STATE]<>'''[STATE]' OR [STATE]='')", "([state]<>'''[STATE]' OR [state]='')")]
    [InlineData("([STATE]=']' OR [STATE]='[')", "([state]=']' OR [state]='[')")]
    public void Literal_WithANameInBracketsOrAQuote_IsCopied(string text, string expected) =>
        Assert.Equal(expected, StoredText.Respell(text, Columns));

    [Theory]
    [InlineData("([other]>(0))")]
    [InlineData("([é]>(0))")]
    public void Name_EqualToNoColumnOrToTwo_StaysAsItIs(string text) =>
        Assert.Equal(text, StoredText.Respell(text, Columns));

    [Theory]
    [InlineData("([STATE]>(0)) ]")]
    [InlineData("([STATE]>(0) AND \"x\">(0))")]
    [InlineData("([STATE]>(0) AND [x")]
    [InlineData("([STATE]>(0) AND [x]]")]
    [InlineData("([STATE]>'x")]
    public void Text_InAnotherFormThanTheStoredOne_StaysAsItIs(string text) =>
        Assert.Equal(text, StoredText.Respell(text, Columns));

    // An application's own check can have a long list of values. The bound is far above what a read in
    // linear time takes, and far below any other.
    [Theory]
    [InlineData("", 30_000)]
    [InlineData("'", 0)]
    public async Task Text_WithThirtyThousandValues_IsReadWithinSeconds(string end, int names)
    {
        string text =
            string.Concat(Enumerable.Repeat("[state]=N'it''s' OR ", 30_000)) + "(1)=(1)" + end;

        var read = await Task.Run(
                () => StoredNames.Read(text),
                TestContext.Current.CancellationToken
            )
            .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

        Assert.Equal(names, read.Count);
    }
}
