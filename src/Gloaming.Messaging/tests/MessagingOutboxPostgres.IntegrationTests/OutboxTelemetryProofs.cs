namespace Gloaming.Messaging.OutboxPostgres.IntegrationTests;

// Proofs that listen to every Gloaming.Messaging activity and instrument in the process run
// alone, so no other test's work reaches their listeners.
[CollectionDefinition("Outbox telemetry", DisableParallelization = true)]
public sealed class OutboxTelemetryProofs;
