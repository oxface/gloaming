using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;

namespace Gloaming.Auditing.Postgres.Tests;

public sealed class EnvelopeTests
{
    [Fact]
    public void CapturesOwnedJsonExactOpaqueKeysAndUtcTimeWithoutInventingInitiator()
    {
        AuditEntry entry;
        using (var document = JsonDocument.Parse("{\"nested\":{\"version\":4}}"))
            entry = new AuditEntry(
                Guid.NewGuid(),
                new DateTimeOffset(2026, 10, 9, 10, 0, 0, TimeSpan.FromHours(3)),
                new ActorContext(Actor.System(new ActorId(" Worker "))),
                " Source ",
                " Action ",
                " Subject ",
                " key ",
                " Accepted ",
                1,
                document.RootElement,
                " Reason ",
                " Tenant "
            );

        Assert.Equal(4, entry.Details.GetProperty("nested").GetProperty("version").GetInt32());
        Assert.Equal(TimeSpan.Zero, entry.OccurredAt.Offset);
        Assert.Equal(7, entry.OccurredAt.Hour);
        Assert.Equal(" Worker ", entry.Attribution.Actor.Id!.Value);
        Assert.Null(entry.Attribution.Initiator);
        Assert.Equal(" Source ", entry.Source);
        Assert.Equal(" Action ", entry.Action);
        Assert.Equal(" Subject ", entry.SubjectType);
        Assert.Equal(" key ", entry.SubjectKey);
        Assert.Equal(" Accepted ", entry.Outcome);
        Assert.Equal(" Tenant ", entry.TenantKey);
        Assert.Equal(" Reason ", entry.ReasonCode);
    }

    [Theory]
    [InlineData("id")]
    [InlineData("attribution")]
    [InlineData("source")]
    [InlineData("action")]
    [InlineData("subject-type")]
    [InlineData("subject-key")]
    [InlineData("outcome")]
    [InlineData("schema-zero")]
    [InlineData("schema-negative")]
    [InlineData("undefined")]
    [InlineData("null")]
    [InlineData("tenant")]
    [InlineData("reason")]
    public void InvalidEnvelopesFailBeforeStaging(string invalid)
    {
        Assert.ThrowsAny<ArgumentException>(() =>
            new AuditEntry(
                invalid == "id" ? Guid.Empty : Guid.NewGuid(),
                DateTimeOffset.UtcNow,
                invalid == "attribution" ? null! : new ActorContext(Actor.Anonymous),
                invalid == "source" ? " " : "module",
                invalid == "action" ? "" : "accepted",
                invalid == "subject-type" ? " " : "subject",
                invalid == "subject-key" ? " " : "key",
                invalid == "outcome" ? " " : "outcome",
                invalid == "schema-zero" ? 0
                    : invalid == "schema-negative" ? -1
                    : 1,
                invalid == "undefined"
                    ? default
                    : JsonSerializer.SerializeToElement(invalid == "null" ? null : new object()),
                reasonCode: invalid == "reason" ? "" : null,
                tenantKey: invalid == "tenant" ? " " : null
            )
        );
    }

    [Theory]
    [InlineData("depth")]
    [InlineData("size")]
    [InlineData("repeated")]
    public void DetailsBeyondTheAdmissionLimitsFailBeforeStaging(string limit)
    {
        using var repeated = JsonDocument.Parse("""{"x":1,"\u0078":2}""");
        var details = limit switch
        {
            "depth" => AuditConsumer.NestedArrays(65),
            "size" => AuditConsumer.CanonicalBytes(1024 * 1024 + 1),
            // A name repeated after unescaping, of which JSONB would keep only the last value.
            _ => repeated.RootElement,
        };

        var failure = Assert.ThrowsAny<JsonException>(() => AuditConsumer.Entry(details: details));

        if (limit == "size")
            Assert.Equal(
                "The audit details value exceeds 1048576 bytes of canonical JSON.",
                failure.Message
            );
        if (limit == "repeated")
            Assert.Equal(
                "The audit details value repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
                failure.Message
            );
    }

    [Fact]
    public void DetailsMayRepeatANameOnlyAcrossObjectsOrInAnotherCase()
    {
        const string json = """{"a":1,"A":2,"o":[{"x":1},{"x":2}]}""";
        using var document = JsonDocument.Parse(json);

        Assert.Equal(json, AuditConsumer.Entry(details: document.RootElement).Details.GetRawText());
    }

    [Fact]
    public void AnonymousAndTenantlessAreExplicitAndIndependentOfOptionalInitiator()
    {
        var entry = AuditConsumer.Entry(
            attribution: new ActorContext(Actor.Anonymous, Actor.Human(new ActorId("initiator")))
        );
        Assert.Equal(ActorKind.Anonymous, entry.Attribution.Actor.Kind);
        Assert.Null(entry.Attribution.Actor.Id);
        Assert.Null(entry.TenantKey);
        Assert.Equal("initiator", entry.Attribution.Initiator!.Id!.Value);
    }
}
