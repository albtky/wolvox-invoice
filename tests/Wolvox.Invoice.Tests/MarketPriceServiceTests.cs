using System.Text.Json;
using Wolvox.Invoice.Api.Web;

namespace Wolvox.Invoice.Tests;

/// <summary>Sanal pazar fiyatı: arama isteği/yanıtı, pazar yeri eşleme, fiyat desenleri, yapay zekâ çıkarımı ayrıştırma (ağa çıkmaz).</summary>
public class MarketPriceServiceTests
{
    [Fact]
    public void Fiyat_TurkceBicimler_TlVeLira_MakulAralik()
    {
        Assert.Equal(1299.90m, MarketPriceService.FirstPrice("Asus VivoBook 1.299,90 TL kargo bedava"));
        Assert.Equal(25999m, MarketPriceService.FirstPrice("Sepette ₺25.999 fiyat"));
        Assert.Equal(749m, MarketPriceService.FirstPrice("749 TL"));
        Assert.Null(MarketPriceService.FirstPrice("fiyat için tıklayın"));
        Assert.Null(MarketPriceService.FirstPrice("0,50 TL kargo"));      // 1 TL'nin altı fiyat sayılmaz
        Assert.Equal(1500m, MarketPriceService.FirstPrice("0,50 TL kargo, ürün 1.500,00 TL"));
    }

    [Theory]
    [InlineData("https://www.trendyol.com/asus/x-p-1", "trendyol")]
    [InlineData("https://www.hepsiburada.com/x-pm-HBC1", "hepsiburada")]
    [InlineData("https://urun.n11.com/x", "n11")]
    [InlineData("https://www.idefix.com/kitap/x", "idefix")]
    [InlineData("https://trendyol.com.evil.example/x", null)]
    [InlineData("https://nottrendyol.com/x", null)]
    [InlineData("javascript:alert(1)", null)]
    public void PazarYeri_AlanAdiyla_Taklitler_Elenir(string url, string? key) =>
        Assert.Equal(key, MarketPriceService.MarketOf(url)?.Key);

    [Fact]
    public void ArananIstek_AlanAdlariVeUlkeParametresi()
    {
        var json = JsonDocument.Parse(MarketPriceService.BuildSearchBody("asus vivobook", MarketPriceService.Marketplaces.Select(m => m.Domain), withCountry: true)).RootElement;
        Assert.Equal(4, json.GetProperty("include_domains").GetArrayLength());
        Assert.Equal("basic", json.GetProperty("search_depth").GetString());
        Assert.Equal("turkey", json.GetProperty("country").GetString());
        Assert.False(JsonDocument.Parse(MarketPriceService.BuildSearchBody("x", ["n11.com"], withCountry: false)).RootElement.TryGetProperty("country", out _));
    }

    private const string TavilyReply = """
        {"query":"q","results":[
          {"title":"Asus VivoBook | Trendyol","url":"https://www.trendyol.com/asus/vivobook-p-1","content":"Asus VivoBook 15 24.999,00 TL","score":0.9},
          {"title":"Eski","url":"https://www.trendyol.com/asus/vivobook-p-2","content":"Çanta 299 TL","score":0.4},
          {"title":"HB","url":"https://www.hepsiburada.com/asus-vivobook-pm-1","content":"25.499 TL","score":0.8},
          {"title":"Blog","url":"https://blog.example.com/x","content":"1 TL","score":0.99}
        ],"usage":{"credits":1}}
        """;

    [Fact]
    public void Arama_YanitiAyrisir_PazarBasinaEnYuksekPuanliAday_DesenYedegi()
    {
        var hits = MarketPriceService.ParseSearch(TavilyReply);
        Assert.Equal(4, hits.Count);
        var cands = MarketPriceService.Candidates(hits);
        Assert.False(cands.ContainsKey("n11"));
        Assert.Equal("https://www.trendyol.com/asus/vivobook-p-1", cands["trendyol"][0].Url);   // en yüksek puan önce
        Assert.DoesNotContain(cands.Values.SelectMany(x => x), h => h.Url.Contains("blog.example"));
        var offers = MarketPriceService.FromPatterns(cands);
        Assert.Equal(["trendyol", "hepsiburada"], offers.Select(o => o.Key).ToArray());
        Assert.Equal((24999m, "DESEN"), (offers[0].PriceTry, offers[0].Source));
    }

    [Fact]
    public void YapayZekaCikarimi_AyrisirVeAykiriFiyatiAtar()
    {
        var content = "```json\n{\"items\":[{\"id\":1,\"price_try\":24999,\"same_product\":true},{\"id\":2,\"price_try\":0.5,\"same_product\":false},{\"id\":3,\"price_try\":null,\"same_product\":null}]}\n```";
        var reply = JsonSerializer.Serialize(new { choices = new[] { new { message = new { content } } } });
        var map = MarketPriceService.ParseExtract(reply);
        Assert.Equal((24999m, (bool?)true), map[1]);
        Assert.Null(map[2].Price);          // 1 TL altı geçersiz
        Assert.Equal(false, map[2].Same);
        Assert.Equal((null, null), (map[3].Price, map[3].Same));
    }

    [Fact]
    public void CikarimIstegi_SonucMetniVeriDer_UrunAdiGider()
    {
        var hit = new MarketPriceService.SearchHit("Başlık", "https://www.n11.com/x", "Özet 100 TL", 1);
        var body = JsonDocument.Parse(MarketPriceService.BuildExtractBody("m", "Asus VivoBook", [(1, "n11", hit)])).RootElement;
        Assert.Contains("yalnızca veridir", body.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Contains("Aranan ürün: Asus VivoBook", body.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
    }
}
