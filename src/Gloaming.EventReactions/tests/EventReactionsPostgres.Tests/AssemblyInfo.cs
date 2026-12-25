using Gloaming.Tests.Infrastructure;

// For the save transaction case; the other reaction cases run on SQLite or no database.
[assembly: AssemblyFixture(typeof(PostgreSqlFixture))]
