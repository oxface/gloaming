using Gloaming.Tests.Infrastructure;

// Share the container, while each test creates its own databases.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
