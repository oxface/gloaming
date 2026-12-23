using Gloaming.Tests.Infrastructure;

// One PostgreSQL and one RabbitMQ container for the project. Every test creates its own databases,
// logins and queue prefix in them.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
[assembly: AssemblyFixture(typeof(RabbitMqFixture))]
