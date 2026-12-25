using Gloaming.EventSourcing.TestSupport;
using Gloaming.Tests.Infrastructure;

namespace Gloaming.EventSourcing.SqlServer.IntegrationTests;

public sealed class SqlServerRegenerationCancellationTests(SqlServerFixture sqlServer)
    : ServerRegenerationCancellationTests(new SqlServerDatabase(sqlServer));
