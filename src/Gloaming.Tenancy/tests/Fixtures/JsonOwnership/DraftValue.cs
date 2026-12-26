namespace JsonOwnershipConsumer;

public sealed record DraftValue(
    string Title,
    SelectionValue? SelectedType,
    List<ReferenceValue> References,
    List<RequirementValue> Requirements
)
{
    private DraftValue()
        : this("", null, [], []) { }
}
