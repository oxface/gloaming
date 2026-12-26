using Gloaming.Messaging;

namespace Gloaming.Messaging.Delivery.IntegrationTests.Rendering;

// The in-process Rendering proofs run one at a time. BrokerTests' activity listener records
// every RabbitMQ publication in this process.
[CollectionDefinition("Rendering")]
public sealed class RenderingProofs;
