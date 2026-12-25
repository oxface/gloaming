using Gloaming.EntityFrameworkCore.Sqlite.CapabilityAuthoring;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Gloaming.EntityFrameworkCore.StrictTablesSqlite.Tests;

// A table as a mapping package adds it to the application's model.
internal static class MappedTable
{
    internal const string Entity = "Probe:main.work";

    internal static void Map(ModelBuilder model) => Configure(model);

    internal static EntityTypeBuilder Configure(ModelBuilder model)
    {
        var row = model.SharedTypeEntity<Dictionary<string, object>>(Entity);
        row.ToTable("work", table => table.HasCheckConstraint("ck_work_revision", "revision >= 0"));
        row.IndexerProperty<string>("Id").HasColumnName("id");
        row.IndexerProperty<string>("Payload").HasColumnName("payload").IsRequired();
        row.IndexerProperty<string>("Tenant").HasColumnName("tenant");
        row.IndexerProperty<long>("Revision").HasColumnName("revision").HasDefaultValue(1L);
        row.HasKey("Id");
        return row.HasSqliteStrictTable();
    }
}
