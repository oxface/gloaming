namespace Gloaming.Messaging.Tests;

// The attempts that FailureLoggingTests runs emit process-wide spans and metrics, which
// InstrumentationTests counts.
[CollectionDefinition(DisableParallelization = true)]
public sealed class AttemptsOutsideInstrumentationTests;
