using Gloaming.Messaging.RabbitMQ.IntegrationTests;
using Gloaming.Tests.Infrastructure;

// Two brokers: NativeRecoveryTests stops and blocks the second one, which no other test uses.
[assembly: AssemblyFixture(typeof(RabbitMqFixture))]
[assembly: AssemblyFixture(typeof(RecoveryBrokerFixture))]
