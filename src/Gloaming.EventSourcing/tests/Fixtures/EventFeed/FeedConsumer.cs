using System.Text.Json;
using Gloaming.EventSourcing.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Gloaming.EventSourcing.FeedProof;

// The feed's native consumer: an ordinary ledger journal and a tenant-qualified review journal,
// generation-qualified output tables and their reducers. The ledger reducer sums signed amounts;
// the review reducer counts named events with complete case-sensitive ownership keys. Both read
// only the canonical envelope, so the same reducers run on every database. Migrations and
// business readers stay consumer-owned; this is a disposable library proof. The tests also write
// to the journals from plain ADO.NET sessions, because capture needs nothing from a writer.
public static class FeedConsumer
{
    public static readonly Guid FeedId = Guid.Parse("00000000-0000-0000-0000-000000000081");
    public static readonly Guid StreamId = Guid.Parse("00000000-0000-0000-0000-000000000082");

    // The PostgreSQL proof keeps the feed in its own schema beside the consumer's app schema.
    public static readonly EventFeedLocation PostgresLocation = new("feed", FeedId);

    public const string PostgresSchema = """
        CREATE SCHEMA app; CREATE SCHEMA feed;
        CREATE TABLE app.ledger(id uuid PRIMARY KEY, stream_id uuid NOT NULL, version bigint NOT NULL,
            name text NOT NULL, schema integer NOT NULL, recorded_at timestamptz NOT NULL,
            payload jsonb NOT NULL, UNIQUE(stream_id, version));
        CREATE TABLE app.reviews(tenant text COLLATE "C" NOT NULL, id uuid NOT NULL, review text COLLATE "C" NOT NULL,
            version bigint NOT NULL, name text NOT NULL, schema integer NOT NULL, payload jsonb NOT NULL,
            PRIMARY KEY(tenant, id), UNIQUE(tenant, review, version));
        CREATE TABLE app.ledger_view(generation text COLLATE "C" NOT NULL, id uuid NOT NULL, amount integer NOT NULL,
            PRIMARY KEY(generation, id));
        CREATE TABLE app.review_view(generation text COLLATE "C" NOT NULL, tenant text COLLATE "C" NOT NULL,
            review text COLLATE "C" NOT NULL, amount integer NOT NULL, PRIMARY KEY(generation, tenant, review));
        """;

    // Seven fractional digits: the envelope keeps six.
    public static readonly DateTimeOffset RecordedAt = new DateTimeOffset(
        2026,
        12,
        20,
        1,
        2,
        3,
        TimeSpan.Zero
    ).AddTicks(1234567);

    public static EventFeedSource[] Sources(string schema) =>
        [
            new(
                "ledger",
                schema,
                "ledger",
                [
                    new("id", EventFeedColumnType.Uuid),
                    new("stream_id", EventFeedColumnType.Uuid),
                    new("version", EventFeedColumnType.WholeNumber),
                    new("name", EventFeedColumnType.Text),
                    new("schema", EventFeedColumnType.WholeNumber),
                    new("recorded_at", EventFeedColumnType.Timestamp),
                    new("payload", EventFeedColumnType.Json),
                ],
                ["stream_id"],
                "version",
                ["id"]
            ),
            new(
                "reviews",
                schema,
                "reviews",
                [
                    new("tenant", EventFeedColumnType.Text),
                    new("id", EventFeedColumnType.Uuid),
                    new("review", EventFeedColumnType.Text),
                    new("version", EventFeedColumnType.WholeNumber),
                    new("name", EventFeedColumnType.Text),
                    new("schema", EventFeedColumnType.WholeNumber),
                    new("payload", EventFeedColumnType.Json),
                ],
                ["tenant", "review"],
                "version",
                ["tenant", "id"]
            ),
        ];

    public static ProjectionGeneration Ledger(
        string generation = "v1",
        string definition = "ledger-v1"
    ) => new("ledger", generation, definition);

    public static ProjectionGeneration Reviews(string generation = "v1") =>
        new("reviews", generation, "review-count-v1");

    public static readonly IProjection<Views> LedgerProjection = new LedgerReducer();
    public static readonly IProjection<Views> ReviewsProjection = new ReviewsReducer();

    // Sums each ledger stream's adjustments into one row per generation.
    private sealed class LedgerReducer : IProjection<Views>
    {
        public async Task ApplyAsync(
            Views database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            foreach (var item in page.Events.Where(x => x.Source == "ledger"))
            {
                Require(item, "ledger.adjusted");

                Guid id = item.StreamKey[0].GetGuid();
                var row = database
                    .Set<LedgerView>()
                    .Local.SingleOrDefault(x => x.Generation == generation && x.Id == id)
                    ?? await database
                        .Set<LedgerView>()
                        .SingleOrDefaultAsync(
                            x => x.Generation == generation && x.Id == id,
                            cancellationToken
                        );
                if (row is null)
                {
                    row = new() { Generation = generation, Id = id };
                    database.Add(row);
                }

                row.Amount += item.Envelope.GetProperty("payload").GetProperty("amount").GetInt32();
            }
        }
    }

    // Counts each tenant's review contributions into one row per generation.
    private sealed class ReviewsReducer : IProjection<Views>
    {
        public async Task ApplyAsync(
            Views database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        )
        {
            foreach (var item in page.Events.Where(x => x.Source == "reviews"))
            {
                Require(item, "review.contributed");

                string tenant = item.StreamKey[0].GetString()!;
                string review = item.StreamKey[1].GetString()!;
                var row = database
                    .Set<ReviewView>()
                    .Local.SingleOrDefault(x =>
                        x.Generation == generation && x.Tenant == tenant && x.Review == review
                    )
                    ?? await database
                        .Set<ReviewView>()
                        .SingleOrDefaultAsync(
                            x =>
                                x.Generation == generation
                                && x.Tenant == tenant
                                && x.Review == review,
                            cancellationToken
                        );
                if (row is null)
                {
                    row = new()
                    {
                        Generation = generation,
                        Tenant = tenant,
                        Review = review,
                    };
                    database.Add(row);
                }

                row.Amount++;
            }
        }
    }

    private static void Require(FeedEvent item, string name)
    {
        if (
            item.Envelope.GetProperty("name").GetString() != name
            || item.Envelope.GetProperty("schema").GetInt32() != 1
        )
            throw new InvalidOperationException(
                "Unknown retained alias/schema stops this projection."
            );
    }

    // One test's reducer, written inline.
    public sealed class Inline(Func<Views, string, FeedPage, CancellationToken, Task> apply)
        : IProjection<Views>
    {
        public Task ApplyAsync(
            Views database,
            string generation,
            FeedPage page,
            CancellationToken cancellationToken
        ) => apply(database, generation, page, cancellationToken);
    }

    public static string Payload(int amount) => JsonSerializer.Serialize(new { amount });

    public sealed class Views(DbContextOptions<Views> options) : DbContext(options)
    {
        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            var ledger = modelBuilder.Entity<LedgerView>();
            ledger.ToTable("ledger_view", "app");
            ledger.HasKey(x => new { x.Generation, x.Id });
            ledger.Property(x => x.Generation).HasColumnName("generation");
            ledger.Property(x => x.Id).HasColumnName("id");
            ledger.Property(x => x.Amount).HasColumnName("amount");
            var reviews = modelBuilder.Entity<ReviewView>();
            reviews.ToTable("review_view", "app");
            reviews.HasKey(x => new
            {
                x.Generation,
                x.Tenant,
                x.Review,
            });
            reviews.Property(x => x.Generation).HasColumnName("generation");
            reviews.Property(x => x.Tenant).HasColumnName("tenant");
            reviews.Property(x => x.Review).HasColumnName("review");
            reviews.Property(x => x.Amount).HasColumnName("amount");
        }
    }

    public sealed class LedgerView
    {
        public string Generation { get; set; } = null!;
        public Guid Id { get; set; }
        public int Amount { get; set; }
    }

    public sealed class ReviewView
    {
        public string Generation { get; set; } = null!;
        public string Tenant { get; set; } = null!;
        public string Review { get; set; } = null!;
        public int Amount { get; set; }
    }
}
