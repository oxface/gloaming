# Visible conversation persistence

The independently selectable [EF transcript package](Gloaming.Conversations.EntityFrameworkCore/README.md)
retains ordered consumer-defined entries. It has no MAF, model-provider, workflow, identity or
required business-audit dependency. A visible proposal/activity timeline is independent of an
agent's reducible working context and native graph checkpoints.

The family has no test project of its own. Its transcript cases are part of the
[Agents behaviour suite](../Gloaming.Agents/tests/TestSupport), which runs on
[PostgreSQL](../Gloaming.Agents/tests/AgentsPostgres.Tests/AgentsPostgres.Tests.csproj),
[SQLite](../Gloaming.Agents/tests/AgentsSqlite.Tests/AgentsSqlite.Tests.csproj) and
[SQL Server](../Gloaming.Agents/tests/AgentsSqlServer.IntegrationTests/AgentsSqlServer.IntegrationTests.csproj);
[Agents.Tests](../Gloaming.Agents/tests/Agents.Tests/Agents.Tests.csproj) proves without a database
that the mapping demands the save guard.
