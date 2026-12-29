using System.Text.Json;
using Gloaming.Messaging.StorageAuthoring;

namespace Gloaming.Messaging.Tests;

// The key rule and the failure-code rule. The shared ArgumentBehaviour proves that every store
// applies them before it uses the transaction.
public sealed class KeyRuleTests
{
    // Cases are named so the theory data itself stays well-formed text.
    private static readonly Dictionary<string, string> RefusedKeys = new()
    {
        ["trailing space"] = "orders ",
        ["NUL"] = "ord\0ers",
        ["lone high surrogate"] = "orders\ud800",
        ["lone low surrogate"] = "\udc00orders",
        ["257 code units"] = new string('k', 257),
        ["blank"] = " \t",
    };

    [Theory]
    [InlineData("trailing space")]
    [InlineData("NUL")]
    [InlineData("lone high surrogate")]
    [InlineData("lone low surrogate")]
    [InlineData("257 code units")]
    [InlineData("blank")]
    public void Key_OutsideTheRule_IsRejectedNamingTheCallersParameter(string refused)
    {
        string key = RefusedKeys[refused];

        Assert.Equal(
            "subscriptionKey",
            Assert
                .Throws<ArgumentException>(() =>
                    MessagingStorageRules.AdmitKey(key, "subscriptionKey")
                )
                .ParamName
        );
        Assert.Equal(
            "routeKeys",
            Assert.Throws<ArgumentException>(() => new OutboxRoutes.Only(["a", key])).ParamName
        );
    }

    [Fact]
    public void Key_AtTheLengthLimitOrWithLeadingOrInnerSpaces_IsAdmitted()
    {
        MessagingStorageRules.AdmitKey(new string('k', 256), "routeKey");
        MessagingStorageRules.AdmitKey("orders east", "routeKey");
        MessagingStorageRules.AdmitKey(" orders", "routeKey");
        MessagingStorageRules.AdmitKey("注文😀", "routeKey");
        Assert.Equal(
            "routeKey",
            Assert
                .Throws<ArgumentNullException>(() =>
                    MessagingStorageRules.AdmitKey(null, "routeKey")
                )
                .ParamName
        );
    }

    // Code points, so the theory data stays printable: the lowest after NUL, a tab, a line feed and
    // the highest below the space.
    [Theory]
    [InlineData(0x01)]
    [InlineData(0x09)]
    [InlineData(0x0A)]
    [InlineData(0x1F)]
    public void Key_WithACharacterBelowTheSpace_IsRejectedAtEveryPosition(int codePoint)
    {
        char refused = (char)codePoint;

        foreach (var key in new[] { $"{refused}orders", $"ord{refused}ers", $"orders{refused}" })
            Assert.Throws<ArgumentException>("routeKey", () =>
                MessagingStorageRules.AdmitKey(key, "routeKey")
            );
    }

    // Control characters above the space sort like any other character, so a key may hold them.
    [Theory]
    [InlineData(0x7F)]
    [InlineData(0x9F)]
    public void Key_WithAControlCharacterAboveTheSpace_IsAdmittedAtEveryPosition(int codePoint)
    {
        char admitted = (char)codePoint;

        foreach (var key in new[] { $"{admitted}orders", $"ord{admitted}ers", $"orders{admitted}" })
            MessagingStorageRules.AdmitKey(key, "routeKey");
    }

    [Fact]
    public void RouteKey_WithATab_IsRejectedByTheEnvelopeWhileItsOtherTextKeepsOne()
    {
        var payload = JsonSerializer.SerializeToElement(new { amount = 7 });

        Assert.Throws<ArgumentException>("routeKey", () =>
            new OutgoingMessage(Guid.NewGuid(), "billing\t", "billing.invoiced", 1, payload)
        );
        _ = new OutgoingMessage(Guid.NewGuid(), "billing", "billing\tinvoiced", 1, payload, "a\tb");
    }

    [Theory]
    [InlineData("trailing space")]
    [InlineData("NUL")]
    [InlineData("lone high surrogate")]
    [InlineData("129 code units")]
    [InlineData("blank")]
    public void FailureCode_OutsideTheTextRule_IsRejectedDirectlyAndInAPolicyDecision(
        string refused
    )
    {
        string code = refused switch
        {
            "trailing space" => "billing.failed ",
            "NUL" => "billing\0failed",
            "lone high surrogate" => "billing.failed\ud800",
            "129 code units" => new string('c', 129),
            _ => " ",
        };

        Assert.Equal(
            "failureCode",
            Assert
                .Throws<ArgumentException>(() =>
                    MessagingFailureRules.AdmitCode(code, "failureCode")
                )
                .ParamName
        );
        // A policy's decision that carries such a code fails its accounting.
        var refusal = Assert.Throws<InvalidOperationException>(() =>
            MessagingFailureRules.Normalize(new FailureDecision.DeadLetter(code))
        );
        Assert.IsType<ArgumentException>(refusal.InnerException);
        MessagingFailureRules.AdmitCode(new string('c', 128), "failureCode");
    }

    [Fact]
    public void RouteAndProducerKeys_WithATrailingSpace_AreRejectedWhileAMessageNameIsAdmitted()
    {
        var payload = JsonSerializer.SerializeToElement(new { amount = 7 });

        Assert.Equal(
            "routeKey",
            Assert
                .Throws<ArgumentException>(() =>
                    new OutgoingMessage(Guid.NewGuid(), "billing ", "billing.invoiced", 1, payload)
                )
                .ParamName
        );
        Assert.Equal(
            "producerKey",
            Assert
                .Throws<ArgumentException>(() =>
                    new IncomingMessage(Guid.NewGuid(), "orders ", "orders.placed", 1, payload)
                )
                .ParamName
        );
        // Only keys refuse a trailing space; other envelope text keeps the shared text rule.
        _ = new OutgoingMessage(Guid.NewGuid(), "billing", "billing.invoiced ", 1, payload);
    }

    [Fact]
    public void WorkflowKey_WithAnEmptyIdOrARefusedTenantKey_IsRejectedNamingTheParameter()
    {
        Assert.Throws<ArgumentOutOfRangeException>("id", () => new WorkflowKey(Guid.Empty));
        Assert.Throws<ArgumentException>("tenantKey", () => new WorkflowKey(Guid.NewGuid(), "a "));
    }

    // The comparison that SQL Server and SQLite intake run in .NET, and that PostgreSQL's jsonb
    // equality runs in SQL; the shared storage suite proves all three agree.
    [Fact]
    public void RetainedDelivery_ComparedWithAMessage_MatchesByJsonValueAndIgnoresTraceContext()
    {
        var message = new IncomingMessage(
            Guid.NewGuid(),
            "orders",
            "orders.placed",
            1,
            JsonElement.Parse("""{"amount":7,"lines":[1,2]}"""),
            "tenant-alpha",
            "conversation",
            "parent",
            "00-0af7651916cd43dd8448eb211c80319c-b7ad6b7169203331-01"
        );

        Assert.True(Retained("""{ "lines": [1, 2.0], "amount": 7e0 }""").HasSameContent(message));
        Assert.False(Retained("""{"amount":7,"lines":[2,1]}""").HasSameContent(message));
        Assert.False(Retained("""{"amount":7,"lines":[1,2]""").HasSameContent(message));
        Assert.False(
            (Retained("""{"amount":7,"lines":[1,2]}""") with { TenantKey = null }).HasSameContent(
                message
            )
        );
        Assert.False(
            (Retained("""{"amount":7,"lines":[1,2]}""") with { SchemaVersion = 2 }).HasSameContent(
                message
            )
        );

        RetainedIncoming Retained(string payload) =>
            new(
                message.ProducerKey,
                message.MessageId,
                0,
                0,
                message.MessageName,
                message.SchemaVersion,
                payload,
                message.TenantKey,
                message.CorrelationId,
                message.CausationId,
                null,
                null
            );
    }
}
