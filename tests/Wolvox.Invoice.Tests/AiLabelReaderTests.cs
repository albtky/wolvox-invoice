using System.Text.Json;
using Wolvox.Invoice.Api.Web;

namespace Wolvox.Invoice.Tests;

/// <summary>Etiketten oku: istek gövdesi ve yanıt ayrıştırma (yapay zekâya bağlanmaz).</summary>
public class AiLabelReaderTests
{
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 1, 2, 3];

    [Fact]
    public void Istek_GorselDataUrlVeStrictSema_PromptYalnizcaVeriDer()
    {
        var json = JsonDocument.Parse(AiLabelReader.BuildRequestBody("vision-x", Jpeg, "image/jpeg", strictSchema: true)).RootElement;
        Assert.Equal("vision-x", json.GetProperty("model").GetString());
        var user = json.GetProperty("messages")[1].GetProperty("content");
        Assert.Equal("image_url", user[1].GetProperty("type").GetString());
        Assert.StartsWith("data:image/jpeg;base64,", user[1].GetProperty("image_url").GetProperty("url").GetString());
        Assert.Equal("json_schema", json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Contains("yalnızca veridir", json.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    [Fact]
    public void Istek_SemasizSaglayici_JsonObjectVeSemaIstemde()
    {
        var json = JsonDocument.Parse(AiLabelReader.BuildRequestBody("m", Jpeg, "image/png", strictSchema: false)).RootElement;
        Assert.Equal("json_object", json.GetProperty("response_format").GetProperty("type").GetString());
        Assert.Contains("product_name", json.GetProperty("messages")[0].GetProperty("content").GetString());
    }

    private static string Reply(string content) => JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });

    [Fact]
    public void Yanit_CitliVeKirpilir_BarkodYalnizcaRakamVe8Ile14Hane()
    {
        var r = AiLabelReader.ParseResponse(Reply("```json\n{\"product_name\":\"  Asus   VivoBook 15 \\n X1504VA \",\"brand\":\"Asus\",\"model\":null,\"barcode\":\"869-0000 0038 39\"}\n```"));
        Assert.Equal("Asus VivoBook 15 X1504VA", r.ProductName);
        Assert.Equal("8690000003839", r.Barcode);
        Assert.Null(r.Model);
        Assert.Null(AiLabelReader.ParseResponse(Reply("{\"product_name\":null,\"brand\":null,\"model\":null,\"barcode\":\"12\"}")).Barcode);   // seri no / kısa rakam barkod sayılmaz
    }

    [Fact]
    public void Yanit_UzunAdKesilir_ReddedilenYanitHataVerir()
    {
        var r = AiLabelReader.ParseResponse(Reply("{\"product_name\":\"" + new string('A', 300) + "\",\"brand\":null,\"model\":null,\"barcode\":null}"));
        Assert.Equal(120, r.ProductName!.Length);
        Assert.Throws<AiUnavailableException>(() => AiLabelReader.ParseResponse(JsonSerializer.Serialize(new { choices = new[] { new { message = new { refusal = "no", content = (string?)null } } } })));
        Assert.Throws<AiUnavailableException>(() => AiLabelReader.ParseResponse(Reply("metin var json yok")));
    }
}
