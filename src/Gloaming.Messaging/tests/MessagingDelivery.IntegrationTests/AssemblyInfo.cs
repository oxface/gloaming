using Gloaming.Messaging.Delivery.IntegrationTests.Rendering;
using Gloaming.Tests.Infrastructure;

// One container of each kind serves the suite, while each test creates its own databases,
// queues and topics. Tests within a class or collection run one after another.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
[assembly: AssemblyFixture(typeof(RabbitMqFixture))]
[assembly: AssemblyFixture(typeof(KafkaFixture))]
