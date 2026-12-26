namespace RelationalOwnershipConsumer;

public sealed class RelationalDocumentRow
{
    public Guid Id { get; set; }
    public string Tenant { get; set; } = "";
    public string Marker { get; set; } = "unchanged scalar";
    public bool Archived { get; set; }
    public TextValue Text { get; set; } = new("Original", null);
    public ReviewValue Review { get; set; } = new();
    public SelectionValue? Selection { get; set; }
    public SnapshotValue Snapshot { get; set; } = new("Original JSON");
    public List<ScaleValue> Defaults { get; set; } = [];
}
