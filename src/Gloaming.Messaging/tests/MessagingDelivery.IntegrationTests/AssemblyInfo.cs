using Gloaming.Messaging.Delivery.IntegrationTests.Rendering;
using Gloaming.Tests.Infrastructure;
using Xunit.Sdk;
using Xunit.v3;

// One container of each kind serves the suite, while each test creates its own databases,
// queues and topics. Test classes run two at a time, which bounds the child processes and the
// load behind their deadlines; tests within a class or collection run one after another.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
[assembly: AssemblyFixture(typeof(RabbitMqFixture))]
[assembly: AssemblyFixture(typeof(KafkaFixture))]
[assembly: Parallelization(Mode = ParallelMode.Collections, MaxThreads = 2)]
