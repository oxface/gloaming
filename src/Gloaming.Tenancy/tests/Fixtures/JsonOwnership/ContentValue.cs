namespace JsonOwnershipConsumer;

public sealed record ContentValue(string Name, List<LevelValue> Levels)
{
    // EF Core 11 cannot constructor-bind complex collections; native materialization uses this path.
    private ContentValue()
        : this("", []) { }
}
