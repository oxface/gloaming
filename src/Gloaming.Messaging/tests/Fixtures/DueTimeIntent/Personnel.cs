using Gloaming.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore;
using Gloaming.Messaging.EntityFrameworkCore.Postgres;
using Gloaming.Messaging.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Gloaming.Messaging.DueTimeProof;

internal abstract class NativeDatabase(DbContextOptions options) : DbContext(options)
{
    protected static void MapDelivery(ModelBuilder model, string schema)
    {
        NativeDueIntents.Map(model, schema);
        model.MapOutboxRows(schema, NativeDueIntents.OutboxName);
    }

    // The registered guards resolve no scoped service, so one provider serves every context.
    private static readonly ServiceProvider Capabilities = new ServiceCollection()
        .AddPostgresDueIntents<PersonnelDatabase>()
        .AddPostgresDueIntents<GrowthDatabase>()
        .BuildServiceProvider();

    // Each call builds new options, and so a new save coordinator.
    internal static DbContextOptions<TContext> Options<TContext>(string connection)
        where TContext : NativeDatabase =>
        new DbContextOptionsBuilder<TContext>()
            .UseNpgsql(connection)
            .ConfigureGloamingCapabilities<TContext>(Capabilities)
            .Options;
}

internal sealed class PersonnelDatabase(DbContextOptions<PersonnelDatabase> options)
    : NativeDatabase(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        MapDelivery(model, "personnel_proof");
        var cases = model.Entity<ProbationCase>();
        cases.ToTable("cases", "personnel_proof");
        cases.HasKey(row => new { row.ScopeKey, row.Id });
        cases.Property(row => row.ScopeKey).HasColumnName("scope_key").UseCollation("C");
        cases.Property(row => row.Id).HasColumnName("id");
    }
}

internal enum CaseStatus
{
    Active = 1,
    Completed = 2,
    Cancelled = 3,
}

internal sealed class ProbationCase
{
    public string ScopeKey { get; set; } = null!;
    public Guid Id { get; set; }
    public Guid OccurrenceId { get; set; }
    public DateTimeOffset DueAt { get; set; }
    public string Assignee { get; set; } = null!;
    public CaseStatus Status { get; set; }
}

// Stages a reminder occurrence with each case, and suppresses it when the case changes. Each
// change starts a new generation; the library reports whether the old one was still pending.
internal static class Personnel
{
    internal const string Route = "personnel.reminder";

    internal static Guid Open(
        PersonnelDatabase database,
        string scope,
        Guid id,
        string assignee,
        DateTimeOffset due
    )
    {
        var row = new ProbationCase
        {
            ScopeKey = scope,
            Id = id,
            Assignee = assignee,
            DueAt = due,
            OccurrenceId = Guid.NewGuid(),
            Status = CaseStatus.Active,
        };
        Stage(database, row);
        database.Add(row);
        return row.OccurrenceId;
    }

    internal static async Task<(Guid Occurrence, Suppression Previous)> ReplaceAsync(
        PersonnelDatabase database,
        string scope,
        Guid id,
        string assignee,
        DateTimeOffset due,
        CancellationToken token
    )
    {
        var row = await LockAsync(database, scope, id, token)
            ?? throw new InvalidOperationException("Admit an existing case.");
        if (row.Status != CaseStatus.Active)
            throw new InvalidOperationException(
                "Only an active case may be extended or reassigned."
            );

        var previous = await NativeDueIntents.SuppressAsync(
            database,
            scope,
            id,
            row.OccurrenceId,
            token
        );
        row.OccurrenceId = Guid.NewGuid();
        row.Assignee = assignee;
        row.DueAt = due;
        Stage(database, row);
        return (row.OccurrenceId, previous);
    }

    internal static async Task<Suppression> FinishAsync(
        PersonnelDatabase database,
        string scope,
        Guid id,
        CaseStatus status,
        CancellationToken token
    )
    {
        if (status is not (CaseStatus.Completed or CaseStatus.Cancelled))
            throw new ArgumentOutOfRangeException(nameof(status));

        var row = await LockAsync(database, scope, id, token)
            ?? throw new InvalidOperationException("Admit an existing case.");
        var result = await NativeDueIntents.SuppressAsync(
            database,
            scope,
            id,
            row.OccurrenceId,
            token
        );
        row.Status = status;
        row.OccurrenceId = Guid.NewGuid();
        return result;
    }

    private static void Stage(PersonnelDatabase database, ProbationCase row) =>
        NativeDueIntents.Stage(
            database,
            row.ScopeKey,
            row.Id,
            row.OccurrenceId,
            row.DueAt,
            Payloads.Create(row.ScopeKey, Route, row.Id, row.OccurrenceId)
        );

    private static async Task<ProbationCase?> LockAsync(
        PersonnelDatabase database,
        string scope,
        Guid id,
        CancellationToken token
    )
    {
        var rows = await database
            .Set<ProbationCase>()
            .FromSql(
                $"SELECT * FROM personnel_proof.cases WHERE scope_key = {scope} AND id = {id} FOR UPDATE"
            )
            .ToArrayAsync(token);
        return rows.SingleOrDefault();
    }
}
