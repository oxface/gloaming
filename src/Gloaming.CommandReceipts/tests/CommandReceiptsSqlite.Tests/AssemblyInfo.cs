using Gloaming.Tests.Infrastructure;

// Share the directory, while each test creates its own database file.
[assembly: AssemblyFixture(typeof(SqliteFixture))]
