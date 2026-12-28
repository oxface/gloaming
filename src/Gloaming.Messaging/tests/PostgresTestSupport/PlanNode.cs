namespace Gloaming.Messaging.TestSupport;

public sealed record PlanNode(
    string Type,
    string? Index,
    string? IndexDefinition,
    string? IndexCondition,
    double Rows,
    double RowsRemovedByFilter
);
