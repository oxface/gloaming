namespace Gloaming.Samples.Wholesale.Api.Endpoints;

public sealed record SubmitDraft(long ExpectedVersion, Guid? OperationId = null);
