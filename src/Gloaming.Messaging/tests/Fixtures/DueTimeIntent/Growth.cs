using Microsoft.EntityFrameworkCore;

namespace Gloaming.Messaging.DueTimeProof;

internal sealed class GrowthDatabase(DbContextOptions<GrowthDatabase> options)
    : NativeDatabase(options)
{
    protected override void OnModelCreating(ModelBuilder model)
    {
        MapDelivery(model, "growth_proof");
        var cycles = model.Entity<ReviewCycle>();
        cycles.ToTable("cycles", "growth_proof");
        cycles.HasKey(row => new { row.ScopeKey, row.PersonId });
        cycles.Property(row => row.ScopeKey).HasColumnName("scope_key").UseCollation("C");
        cycles.Property(row => row.PersonId).HasColumnName("person_id");
    }
}

internal sealed class ReviewCycle
{
    public string ScopeKey { get; set; } = null!;
    public Guid PersonId { get; set; }
    public DateTimeOffset ApprovedClosureAt { get; set; }
    public DateTimeOffset PreparationAt { get; set; }
    public Guid OccurrenceId { get; set; }
}

// A second module in its own schema, staging caller-computed preparation dates.
internal static class Growth
{
    internal const string Route = "growth.prepare-review";

    // The caller supplies its calculated date. No annual/cron/calendar policy is inferred here.
    internal static async Task<Guid> ApprovedClosureAsync(
        GrowthDatabase database,
        string scope,
        Guid person,
        DateTimeOffset closure,
        DateTimeOffset preparation,
        CancellationToken token
    )
    {
        var row = await LockAsync(database, scope, person, token);
        if (row is null)
        {
            row = new ReviewCycle { ScopeKey = scope, PersonId = person };
            database.Add(row);
        }
        else
            await NativeDueIntents.SuppressAsync(database, scope, person, row.OccurrenceId, token);

        row.ApprovedClosureAt = closure;
        row.PreparationAt = preparation;
        row.OccurrenceId = Guid.NewGuid();
        NativeDueIntents.Stage(
            database,
            scope,
            person,
            row.OccurrenceId,
            preparation,
            Payloads.Create(scope, Route, person, row.OccurrenceId)
        );
        return row.OccurrenceId;
    }

    private static async Task<ReviewCycle?> LockAsync(
        GrowthDatabase database,
        string scope,
        Guid person,
        CancellationToken token
    )
    {
        var rows = await database
            .Set<ReviewCycle>()
            .FromSql(
                $"SELECT * FROM growth_proof.cycles WHERE scope_key = {scope} AND person_id = {person} FOR UPDATE"
            )
            .ToArrayAsync(token);
        return rows.SingleOrDefault();
    }
}
