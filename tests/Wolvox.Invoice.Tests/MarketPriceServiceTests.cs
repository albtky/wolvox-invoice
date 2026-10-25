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
        var offers = MarketPriceService.FromPatterns(cands, null, "asus vivobook");
        Assert.Equal(["trendyol", "hepsiburada", "n11", "idefix"], offers.Select(o => o.Key).ToArray());   // sonucu olmayanlar arama bağlantısıyla gelir
        Assert.Equal((24999m, "DESEN"), (offers[0].PriceTry, offers[0].Source));
        Assert.Equal(("ARAMA", null), (offers[2].Source, offers[2].PriceTry));
        Assert.Equal("https://www.n11.com/arama?q=asus%20vivobook", offers[2].Url);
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
        var body = JsonDocument.Parse(MarketPriceService.BuildExtractBody("m", "Asus VivoBook", [(1, "n11", hit)], "X1504VABQ5456")).RootElement;
        Assert.Contains("Model kodu: X1504VABQ5456", body.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Contains("yalnızca veridir", body.GetProperty("messages")[0].GetProperty("content").GetString());
        Assert.Contains("Aranan ürün: Asus VivoBook", body.GetProperty("messages")[1].GetProperty("content").GetString());
        Assert.Equal("json_object", body.GetProperty("response_format").GetProperty("type").GetString());
    }
    [Theory]
    [InlineData("Asus VivoBook 15 X1504VA-BQ5456 Core 7 150U 16 GB 1 TB SSD 15.6 Full HD Notebook", "X1504VABQ5456")]
    [InlineData("HP 15-fd0034nt 8GB 512GB SSD", "15FD0034NT")]
    [InlineData("Logitech B170 Wireless Mouse", null)]
    [InlineData("Lenovo IdeaPad 15 i7-1355U 16GB 1TB W11H", null)]
    [InlineData("Samsung S24F350 24 inç monitör", "S24F350")]
    public void ModelKodu_UzunHarfRakamParcasi_BellekIslemciKodSayilmaz(string name, string? code) =>
        Assert.Equal(code, MarketPriceService.ModelCode(name));

    [Fact]
    public void ModelEslesmesi_BaslikVeAdreste_IsaretsizAranir()
    {
        var hit = new MarketPriceService.SearchHit("ASUS VivoBook 15 X1504VA-BQ5456 8GB", "https://www.trendyol.com/asus/x-p-1", "", 1);
        Assert.True(MarketPriceService.HasModel(hit, "X1504VABQ5456"));
        Assert.False(MarketPriceService.HasModel(hit, "X1504VANJ412"));
        Assert.True(MarketPriceService.HasModel(new("t", "https://www.trendyol.com/asus/vivobook-x1504va-bq5456-p-9", "", 1), "X1504VABQ5456"));   // adreste tire ile
    }

    [Fact]
    public void Desen_AyniModelKodluAdayOnceGelir_ArananFiyatliAdayYoksaAramaBaglantisi()
    {
        var cands = new Dictionary<string, List<MarketPriceService.SearchHit>>
        {
            ["trendyol"] = [new("ASUS VivoBook X1504VA-NJ412 36.799 TL", "https://www.trendyol.com/asus/a-p-1", "36.799 TL", 0.9), new("ASUS VivoBook X1504VA-BQ5456", "https://www.trendyol.com/asus/b-p-2", "27.999,00 TL", 0.5)],
        };
        var offers = MarketPriceService.FromPatterns(cands, "X1504VABQ5456", "Asus X1504VA-BQ5456");
        Assert.Equal((27999m, true), (offers[0].PriceTry, offers[0].Exact));   // yüksek puanlı ama farklı modeldense, model kodlu aday seçilir
        Assert.Equal(("ARAMA", true), (offers[1].Source, offers[1].PriceTry is null));
    }

    [Fact]
    public void AramaBaglantisi_HerPazarYerinin_KendiSayfasi_TurkceKarakterKacisli()
    {
        Assert.Equal("https://www.trendyol.com/sr?q=ak%C4%B1ll%C4%B1%20saat", MarketPriceService.Marketplaces[0].SearchUrl("akıllı saat"));
        Assert.Equal("https://www.hepsiburada.com/ara?q=a%26b", MarketPriceService.Marketplaces[1].SearchUrl("a&b"));
        Assert.Equal("https://www.idefix.com/arama?q=x", MarketPriceService.Marketplaces[3].SearchUrl("x"));
    }
    [Theory]
    [InlineData("https://www.hepsiburada.com/ara?q=asus+vivobook+15", true)]
    [InlineData("https://www.trendyol.com/sr?q=asus", true)]
    [InlineData("https://www.n11.com/arama?q=asus", true)]
    [InlineData("https://www.trendyol.com/asus-vivobook-y-s5205", true)]
    [InlineData("https://www.trendyol.com/asus/laptop-x-c103108", true)]
    [InlineData("https://www.trendyol.com/asus/vivobook-15-x1504va-bq5456-p-1107425425", false)]
    [InlineData("https://www.hepsiburada.com/asus-vivobook-15-pm-HBCV0001", false)]
    public void ListelemeSayfasi_UrunSayfasiDegil(string url, bool listing) => Assert.Equal(listing, MarketPriceService.IsListingUrl(url));

    [Theory]
    [InlineData("Asus VivoBook X1504VA-BQ5456 16 GB 1 TB SSD", "ASUS VIVOBOOK X1504VA-BQ5456 8GB RAM 512GB SSD", "Bellek/depolama farklı: sayfada 512GB 8GB, sizde 16GB 1TB")]
    [InlineData("Asus VivoBook 16 GB 1 TB", "ASUS Vivobook 16GB 1TB SSD", null)]
    [InlineData("Logitech mouse", "Logitech B170 Mouse 8GB", null)]
    public void OzellikFarki_BellekDepolamaUyusmazsaNotVerilir(string searched, string title, string? note) =>
        Assert.Equal(note, MarketPriceService.SpecNote(searched, title));
}