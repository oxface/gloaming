namespace RelationalOwnershipConsumer;

public sealed class ArrayData
{
    public int[] Numbers { get; set; } = [1];
    public List<string> Names { get; set; } = ["Original"];
    public ReferenceCode Code { get; set; } = new("Original");
}
