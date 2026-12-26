namespace RelationalOwnershipConsumer;

public sealed class ValueShapesRow
{
    public Guid Id { get; set; }
    public string Tenant { get; set; } = "";
    public Coordinate Position { get; set; } = new(1, 2);
    public Coordinate? OptionalPosition { get; set; }
    public ArrayData Data { get; set; } = new();
    public OptionalValue? OptionalData { get; set; }
    public string[] RootArray { get; set; } = ["Original"];
    public List<string> RootList { get; set; } = ["Original"];
    public string[] JsonArray { get; set; } = ["Original"];
}
