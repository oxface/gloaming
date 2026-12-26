namespace Gloaming.Samples.Wholesale.Sales.Contracts;

// Reuse OperationId only for equal retries. Omission selects the original unreceipted command.
public sealed record SubmitDraftOrder(Guid Id, long ExpectedVersion, Guid? OperationId = null);
