using System.Text.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Tests;

// The contribution contract and its stored format, without a database.
public sealed class ContributionContractTests
{
    private static readonly DateTimeOffset Due = new(2030, 3, 15, 9, 0, 0, TimeSpan.Zero);
    private static readonly Guid CompletionId = Guid.Parse("00000000-0000-0000-0000-000000000073");
    private static readonly Guid SignalId = Guid.Parse("00000000-0000-0000-0000-000000000074");
    private static readonly Guid OutcomeId = Guid.Parse("00000000-0000-0000-0000-000000000075");

    // Stored sets are read back by these names, so renaming a public member must not change them.
    [Fact]
    public void StoredExpectedSetAndCompletion_FromADefinition_AreWrittenUnderTheFixedNames()
    {
        var completion = new OutgoingMessage(
            CompletionId,
            "selected-route",
            "consumer.completed",
            9,
            JsonElement.Parse("""{"body":"retained"}"""),
            "tenant",
            "conversation",
            "cause",
            "00-0123456789abcdef0123456789abcdef-0123456789abcdef-01",
            "vendor=old"
        );
        var stored = RetainedContributionSet.From(
            new(["ben", "Ana"], 1, completion, new(Due, Message(SignalId), Message(OutcomeId)))
        );

        Assert.Equal("""{"Protocol":1,"Identities":["Ana","ben"],"Required":1}""", stored.Expected);
        Assert.Equal(
            """{"Protocol":1,"Message":{"MessageId":"00000000-0000-0000-0000-000000000073","RouteKey":"selected-route","MessageName":"consumer.completed","SchemaVersion":9,"Payload":{"body":"retained"},"TenantKey":"tenant","CorrelationId":"conversation","CausationId":"cause","TraceParent":"00-0123456789abcdef0123456789abcdef-0123456789abcdef-01","TraceState":"vendor=old"}}""",
            stored.Completion
        );
        Assert.Equal(Due, stored.DueAt);
        Assert.Contains(SignalId.ToString("D"), stored.TimeoutSignal, StringComparison.Ordinal);
        Assert.Contains(OutcomeId.ToString("D"), stored.TimeoutOutcome, StringComparison.Ordinal);
        Assert.Equal(ContributionSetState.Open, stored.State);
    }

    [Fact]
    public void ContributionSetDefinition_WithInvalidContributorsRequiredCountOrTimeout_IsRejected()
    {
        Assert.Equal("expected", Refused([], 1));
        Assert.Equal("expected", Refused(["ana", "ana"], 1));
        Assert.Equal("expected", Refused(["ana", "ben "], 1));
        Assert.Equal("expected", Refused(["ana", "ben\0"], 1));
        Assert.Equal("required", Refused(["ana"], 0));
        Assert.Equal("required", Refused(["ana"], 2));
        Assert.Equal(
            "timeout",
            Refused(["ana"], 1, new(Due, Message(CompletionId), Message(OutcomeId)))
        );
        Assert.Equal(
            "timeout",
            Refused(["ana"], 1, new(Due, Message(SignalId), Message(CompletionId)))
        );
        Assert.Equal(
            "outcome",
            Assert
                .Throws<ArgumentException>(() =>
                    new ContributionTimeout(Due, Message(SignalId), Message(SignalId))
                )
                .ParamName
        );
        Assert.Equal(
            "dueAt",
            Assert
                .Throws<ArgumentException>(() =>
                    new ContributionTimeout(Due.AddTicks(1), Message(SignalId), Message(OutcomeId))
                )
                .ParamName
        );

        static string? Refused(
            IEnumerable<string> expected,
            int required,
            ContributionTimeout? timeout = null
        ) =>
            Assert
                .ThrowsAny<ArgumentException>(() =>
                    new ContributionSetDefinition(
                        expected,
                        required,
                        Message(CompletionId),
                        timeout
                    )
                )
                .ParamName;
    }

    [Fact]
    public void ContributionSetDefinitionAndValue_AfterTheirSourcesChange_KeepTheirOwnCopies()
    {
        string[] expected = ["ben", "ana"];
        var definition = new ContributionSetDefinition(expected, 1, Message(CompletionId), null);
        expected[0] = "cyd";
        Assert.Equal(["ana", "ben"], definition.Expected);

        ContributionValue value;
        using (var source = JsonDocument.Parse("""{"value":17}"""))
            value = new("answer", 1, source.RootElement);
        Assert.Equal(17, value.Payload.GetProperty("value").GetInt32());
    }

    [Theory]
    [InlineData("name", " ", 1, "1")]
    [InlineData("name", "a\0", 1, "1")]
    [InlineData("schemaVersion", "answer", 0, "1")]
    [InlineData("payload", "answer", 1, "null")]
    public void Contribution_WithAnInvalidNameVersionOrPayload_IsRejected(
        string parameter,
        string name,
        int version,
        string payload
    ) =>
        Assert.Equal(
            parameter,
            Assert
                .ThrowsAny<ArgumentException>(() =>
                    new ContributionValue(name, version, JsonElement.Parse(payload))
                )
                .ParamName
        );

    // One admitted JSON rule per envelope; Gloaming.Json's suites prove every rule.
    [Fact]
    public void ContributionPayload_WithARepeatedPropertyName_IsRejected() =>
        Assert.Throws<JsonException>(() =>
            new ContributionValue("answer", 1, JsonElement.Parse("""{"x":1,"x":2}"""))
        );

    private static OutgoingMessage Message(Guid id) =>
        new(id, "route", "name", 1, JsonElement.Parse("{}"));
}
