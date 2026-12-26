namespace Gloaming.Messaging.Delivery.IntegrationTests.Processes;

// The test stops the shared broker's application, so it runs alone.
[CollectionDefinition(DisableParallelization = true)]
public sealed class BrokerOutages;
