using System.Text;
using System.Text.Json;

namespace Gloaming.Json.Tests;

public sealed class AdmissionTests
{
    // Consumers use the fixed limits where C# asks for a constant, as this attribute does.
    [Theory]
    [InlineData(JsonAdmission.MaxDepth, 64)]
    [InlineData(TextAdmission.MaxLength, 256)]
    public void FixedLimit_UsedAsAConstant_IsTheDocumentedValue(int limit, int documented)
    {
        Assert.Equal(documented, limit);
    }

    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void Depth_AtTheReaderLimitOrOneOver_IsAdmittedOnlyAtTheLimit(int depth)
    {
        string json = new string('[', depth) + "1" + new string(']', depth);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });

        if (depth > 64)
        {
            Assert.ThrowsAny<JsonException>(() =>
                JsonAdmission.Admit(document.RootElement, "value")
            );
            return;
        }

        Assert.Equal(json, JsonAdmission.Admit(document.RootElement, "value").GetRawText());
    }

    [Fact]
    public void Value_AfterItsSourceDocumentIsDisposed_KeepsItsText()
    {
        const string json = "{\"quantity\":2.5,\"items\":[1,-2,3.0e1],\"name\":\"résumé\"}";
        var document = JsonDocument.Parse(json);

        var admitted = JsonAdmission.Admit(document.RootElement, "value");
        document.Dispose();

        Assert.Equal(json, admitted.GetRawText());
        Assert.Equal(2.5m, admitted.GetProperty("quantity").GetDecimal());
    }

    [Fact]
    public void Value_OnAdmission_IsCopiedOnce()
    {
        const int Size = 512 * 1024;
        byte[] json = Encoding.UTF8.GetBytes("{\"a\":\"" + new string('x', Size) + "\"}");
        using var document = JsonDocument.Parse(json);
        _ = JsonAdmission.Admit(document.RootElement, "value");

        long before = GC.GetAllocatedBytesForCurrentThread();
        var admitted = JsonAdmission.Admit(document.RootElement, "value");
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.Equal(Size, admitted.GetProperty("a").GetString()!.Length);
        Assert.InRange(allocated, json.Length, 2L * json.Length - 1);
    }

    [Fact]
    public void Value_OfADisposedDocument_IsRejectedAsDisposed()
    {
        var document = JsonDocument.Parse("""{"a":1}""");
        var value = document.RootElement;
        document.Dispose();

        Assert.Throws<ObjectDisposedException>(() => JsonAdmission.Admit(value, "value"));
    }

    // The parser's own exception quotes the repeated name, so admission does not keep it.
    [Theory]
    [InlineData("""{"a":1,"\u0061":2}""")]
    [InlineData("""{"secret":1,"\u0073ecret":2}""")]
    public void RepeatedNameRejection_ForAnEscapedDuplicate_HasNoInnerException(string json)
    {
        using var document = JsonDocument.Parse(json);

        var rejection = Assert.Throws<JsonException>(() =>
            JsonAdmission.Admit(document.RootElement, "value")
        );
        Assert.Null(rejection.InnerException);
    }

    [Fact]
    public void JsonNull_AsTheWholeValue_IsAdmitted()
    {
        using var document = JsonDocument.Parse("null");

        Assert.Equal(
            JsonValueKind.Null,
            JsonAdmission.Admit(document.RootElement, "value").ValueKind
        );
    }

    [Fact]
    public void UndefinedValueOrBlankSubject_OnAdmission_IsAnArgumentError()
    {
        using var document = JsonDocument.Parse("{}");

        Assert.Equal(
            "value",
            Assert.Throws<ArgumentException>(() => JsonAdmission.Admit(default, "value")).ParamName
        );
        Assert.Throws<ArgumentNullException>(() =>
            JsonAdmission.Admit(document.RootElement, null!)
        );
        Assert.Throws<ArgumentException>(() => JsonAdmission.Admit(document.RootElement, " "));
    }
}
