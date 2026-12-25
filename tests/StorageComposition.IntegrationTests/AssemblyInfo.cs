using Gloaming.Tests.Infrastructure;

// Share the containers, while each test creates its own database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
[assembly: AssemblyFixture(typeof(SqlServerFixture))]
