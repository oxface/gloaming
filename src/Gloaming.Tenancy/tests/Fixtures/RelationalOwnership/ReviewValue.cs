namespace RelationalOwnershipConsumer;

public sealed class ReviewValue
{
    public string Status { get; set; } = "draft";
    public NotesValue Notes { get; set; } = new();
    public SelectionValue? SelectedType { get; set; }
}
