using System.Text.Json;
using Gloaming.ActorIdentity;
using Gloaming.Auditing.EntityFrameworkCore;
using Gloaming.Auditing.TestSupport;

namespace Gloaming.Auditing.Postgres.Tests;

public sealed class EnvelopeTests
{
    [Fact]
    public void AuditEntry_OnConstruction_KeepsTextExactlyCopiesDetailsAndConvertsTimeToUtc()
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
                1,
                document.RootElement,
                " Accepted ",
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

    [Fact]
    public void AuditEntry_WithoutOptionalValues_IsAcceptedWithoutAReasonOrTenant()
    {
        var entry = AuditConsumer.Entry();

        Assert.Equal("accepted", entry.Outcome);
        Assert.Null(entry.ReasonCode);
        Assert.Null(entry.TenantKey);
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
    public void AuditEntry_WithAnInvalidValue_IsRejectedOnConstruction(string invalid)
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
                invalid == "schema-zero" ? 0
                    : invalid == "schema-negative" ? -1
                    : 1,
                invalid == "undefined"
                    ? default
                    : JsonSerializer.SerializeToElement(invalid == "null" ? null : new object()),
                invalid == "outcome" ? " " : "outcome",
                reasonCode: invalid == "reason" ? "" : null,
                tenantKey: invalid == "tenant" ? " " : null
            )
        );
    }

    // Audit text is bound to PostgreSQL text columns, three of them in the subject-timeline
    // B-tree index, so each value follows the envelope text rule of Gloaming.Json. Cases are
    // named so the theory data itself stays well-formed.
    private static readonly Dictionary<string, string> UnstorableText = new()
    {
        ["NUL"] = "subject\0key",
        ["lone high surrogate"] = "ab\ud800cd",
        ["lone low surrogate"] = "ab\udc00cd",
        ["257 code units"] = new('k', 257),
    };

    private static readonly string[] TextFields =
    [
        "source",
        "action",
        "subjectType",
        "subjectKey",
        "outcome",
        "reasonCode",
        "tenantKey",
    ];

    public static TheoryData<string, string> UnstorableTextCases()
    {
        var cases = new TheoryData<string, string>();
        foreach (string field in TextFields)
        foreach (string text in UnstorableText.Keys)
            cases.Add(field, text);
        return cases;
    }

    [Theory]
    [MemberData(nameof(UnstorableTextCases))]
    public void EnvelopeText_WithNulUnpairedSurrogateOrOver256CodeUnits_IsRejectedOnConstruction(
        string field,
        string text
    )
    {
        var rejection = Assert.Throws<ArgumentException>(() => Text(field, UnstorableText[text]));

        Assert.Equal(field, rejection.ParamName);
        Assert.StartsWith(
            text switch
            {
                "NUL" => "Text cannot contain NUL characters",
                "257 code units" => "Text cannot exceed 256 UTF-16 code units.",
                _ => "Text cannot contain an unpaired surrogate",
            },
            rejection.Message
        );
    }

    public static TheoryData<string> TextFieldCases() => [.. TextFields];

    [Theory]
    [MemberData(nameof(TextFieldCases))]
    public void EnvelopeText_At256CodeUnitsWithSurrogatePairs_IsKeptExactly(string field)
    {
        // 127 pairs and two other characters: a surrogate pair counts as two code units.
        string longest = "a" + string.Concat(Enumerable.Repeat("\ud83d\ude00", 127)) + "b";
        var entry = Text(field, longest);

        Assert.Equal(
            longest,
            field switch
            {
                "source" => entry.Source,
                "action" => entry.Action,
                "subjectType" => entry.SubjectType,
                "subjectKey" => entry.SubjectKey,
                "outcome" => entry.Outcome,
                "reasonCode" => entry.ReasonCode,
                _ => entry.TenantKey,
            }
        );
    }

    private static AuditEntry Text(string field, string value) =>
        new(
            Guid.NewGuid(),
            DateTimeOffset.UtcNow,
            new ActorContext(Actor.Anonymous),
            field == "source" ? value : "module",
            field == "action" ? value : "accepted",
            field == "subjectType" ? value : "subject",
            field == "subjectKey" ? value : "key",
            1,
            JsonSerializer.SerializeToElement(new { version = 1 }),
            field == "outcome" ? value : "outcome",
            field == "reasonCode" ? value : "reason",
            field == "tenantKey" ? value : "tenant"
        );

    [Theory]
    [InlineData("depth")]
    [InlineData("repeated")]
    public void Details_TooDeepOrWithARepeatedName_AreRejectedOnConstruction(string limit)
    {
        using var repeated = JsonDocument.Parse("""{"x":1,"\u0078":2}""");
        var details = limit switch
        {
            "depth" => AuditConsumer.NestedArrays(65),
            // A name repeated after unescaping, of which JSONB would keep only the last value.
            _ => repeated.RootElement,
        };

        var failure = Assert.ThrowsAny<JsonException>(() => AuditConsumer.Entry(details: details));

        if (limit == "repeated")
            Assert.Equal(
                "The audit details value repeats a property name within one object, and PostgreSQL JSONB keeps only the last one.",
                failure.Message
            );
    }

    [Fact]
    public void Details_WithANameRepeatedAcrossObjectsOrInAnotherCase_AreAccepted()
    {
        const string json = """{"a":1,"A":2,"o":[{"x":1},{"x":2}]}""";
        using var document = JsonDocument.Parse(json);

        Assert.Equal(json, AuditConsumer.Entry(details: document.RootElement).Details.GetRawText());
    }

    [Fact]
    public void AuditEntry_AnonymousWithoutATenant_KeepsItsInitiator()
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
