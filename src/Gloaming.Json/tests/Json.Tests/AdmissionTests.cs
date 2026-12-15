using System.Text;
using System.Text.Json;

namespace Gloaming.Json.Tests;

public sealed class AdmissionTests
{
    [Theory]
    [InlineData(64)]
    [InlineData(65)]
    public void DepthMatchesRetainedReadersEvenWhenTheProducerAllowedMore(int depth)
    {
        string json = new string('[', depth) + "1" + new string(']', depth);
        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 128 });

        Assert.Equal(64, JsonAdmission.MaximumDepth);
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
    public void AdmittedValueKeepsItsTextAndOutlivesTheSourceDocument()
    {
        const string json = "{\"quantity\":2.5,\"items\":[1,-2,3.0e1],\"name\":\"résumé\"}";
        var document = JsonDocument.Parse(json);

        var admitted = JsonAdmission.Admit(document.RootElement, "value");
        document.Dispose();

        Assert.Equal(json, admitted.GetRawText());
        Assert.Equal(2.5m, admitted.GetProperty("quantity").GetDecimal());
    }

    [Fact]
    public void AdmissionCopiesTheValueOnce()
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
    public void OversizedValueIsRejectedWithoutACopy()
    {
        byte[] json = Encoding.UTF8.GetBytes("\"" + new string('x', 2 * 1024 * 1024) + "\"");
        using var document = JsonDocument.Parse(json);
        Assert.Throws<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"));

        long before = GC.GetAllocatedBytesForCurrentThread();
        Assert.Throws<JsonException>(() => JsonAdmission.Admit(document.RootElement, "value"));
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        Assert.InRange(allocated, 0, json.Length / 16);
    }

    [Fact]
    public void ValueOfADisposedDocumentIsRejectedAsDisposed()
    {
        var document = JsonDocument.Parse("""{"a":1}""");
        var value = document.RootElement;
        document.Dispose();

        Assert.Throws<ObjectDisposedException>(() => JsonAdmission.Admit(value, "value"));
    }

    [Fact]
    public void JsonNullIsAdmittedForCallersThatAllowIt()
    {
        using var document = JsonDocument.Parse("null");

        Assert.Equal(
            JsonValueKind.Null,
            JsonAdmission.Admit(document.RootElement, "value").ValueKind
        );
    }

    [Fact]
    public void UndefinedValueOrBlankSubjectIsRejectedAsAnArgument()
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
