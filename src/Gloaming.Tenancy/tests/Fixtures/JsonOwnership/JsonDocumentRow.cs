namespace JsonOwnershipConsumer;

public sealed class JsonDocumentRow
{
    public Guid Id { get; set; }
    public string Tenant { get; set; } = "";
    public string Marker { get; set; } = "unchanged scalar";
    public bool Archived { get; set; }
    public ContentValue Content { get; set; } = new("Original", [new("basic", "Original level")]);
    public DraftValue Draft { get; set; } = new("Draft", null, [], [new("basic", Priority.High)]);

    // EF populates an existing collection on reload; seed defaults explicitly on creation.
    public List<ScaleValue> Defaults { get; set; } = [];
}
