using Wolvox.Invoice.Api.Web;
using Xunit;

namespace Wolvox.Invoice.Tests;

public class MarketSearchTests
{
    private static readonly MarketSite N11 = MarketSearch.Sites.First(s => s.Key == "n11");
    private static readonly DateTime Now = new(2026, 10, 25, 12, 0, 0, DateTimeKind.Utc);
    private const string Query = "Asus Vivobook 15 X1504VA-BQ5456 Intel Core 7 150U 8GB 512GB SSD";

    // n11 arama sayfasından (2026-10-25) kısaltılmış gerçek biçim
    private const string SearchHtml = """
        <html><script type="application/ld+json">{"@type":"Organization","name":"n11.com"}</script>
        <script type="application/ld+json">{"@type":"ItemList","itemListElement":[
        {"@type":"ListItem","position":1,"item":{"@type":"Product","name":"Asus Vivobook X1504VA-BQ5456 Core7-150U 8 GB 512 GB SSD 15.6\" Free Dos Dizüstü Bilgisayar","url":"https://www.n11.com/urun/asus-vivobook-x1504va-bq5456-core7-150u-8-gb-512-gb-ssd-120657061","offers":{"@type":"Offer","priceCurrency":"TRY","availability":"https://schema.org/InStock","price":"29393","priceSpecification":{"@type":"UnitPriceSpecification","priceType":"https://schema.org/ListPrice","price":"30940","priceCurrency":"TRY"}}}},
        {"@type":"ListItem","position":2,"item":{"@type":"Product","name":"Asus Vivobook X1504VA-BQ5456A002 Core7-150U 16 GB 512 GB SSD 15.6\" Free Dos Dizüstü Bilgisayar","url":"https://www.n11.com/urun/asus-vivobook-x1504va-bq5456a002-core7-150u-16-gb-512-gb-ssd-120657079","offers":{"@type":"Offer","priceCurrency":"TRY","price":"33999"}}},
        {"@type":"ListItem","position":3,"item":{"@type":"Product","name":"Vivobook 15 Laptop Kılıfı Koruyucu Çanta","url":"https://www.n11.com/urun/vivobook-kilif-1","offers":{"@type":"Offer","priceCurrency":"TRY","price":"199"}}}
        ]}</script></html>
        """;

    [Fact]
    public void AramaSayfasi_AdaylarVeFiyatlarOkunur()
    {
        var raws = MarketSearch.ParseCandidates(SearchHtml, N11, Now);
        Assert.Equal(3, raws.Count);
        var first = raws.First(r => r.Url.EndsWith("120657061"));
        Assert.Equal(29393m, first.Price);
        Assert.Equal(30940m, first.List);
        Assert.Equal("Stokta", first.Stock);
    }

    [Fact]
    public void Siralama_CelismeliElenir_AyniModelOnde()
    {
        var o = MarketSearch.Rank(MarketSearch.ParseCandidates(SearchHtml, N11, Now), Query);
        var c = Assert.Single(o.Items);
        Assert.EndsWith("120657061", c.Url);
        Assert.Equal(30940m, c.PriceTry);        // liste fiyatı
        Assert.Equal(29393m, c.CartPriceTry);    // güncel (sepet) fiyat
        Assert.True(c.Exact);
        Assert.Equal(2, o.Rejected.Count);       // 16GB RAM ve kılıf elendi
        Assert.Equal(3, o.Total);
    }

    [Theory]
    [InlineData("https://www.n11.com/arama?q=x", true)]
    [InlineData("https://n11.com/urun/x", true)]
    [InlineData("http://www.n11.com/urun/x", false)]
    [InlineData("https://evil.com/?www.n11.com", false)]
    [InlineData("https://www.n11.com.evil.com/urun/x", false)]
    [InlineData("https://user:pw@www.n11.com/urun/x", false)]
    [InlineData("https://www.n11.com:8443/urun/x", false)]
    public void AdresDogrulama(string url, bool ok)
    {
        if (ok) MarketSearch.ValidUrl(url, N11); else Assert.Throws<MarketSearch.FetchException>(() => MarketSearch.ValidUrl(url, N11));
    }

    [Fact]
    public void UrunSayfasi_TekilOfferFiyati()
    {
        const string page = """<script type="application/ld+json">{"@type":"Product","name":"X","offers":{"@type":"Offer","priceCurrency":"TRY","price":"29393.00","priceSpecification":{"@type":"UnitPriceSpecification","priceType":"https://schema.org/ListPrice","price":"30940.00","priceCurrency":"TRY"}}}</script>""";
        var p = MarketSearch.ParseProductPage(page, Now);
        Assert.Equal(29393m, p!.Value.Price);
        Assert.Equal(30940m, p.Value.List);
    }

    [Theory]
    [InlineData("""{"@type":"Product","offers":{"@type":"AggregateOffer","lowPrice":"1"}}""")]                                        // aralık
    [InlineData("""{"@type":"Product","offers":{"@type":"Offer","priceCurrency":"USD","price":"10"}}""")]                              // TRY değil
    [InlineData("""{"@type":"Product","offers":{"@type":"Offer","priceCurrency":"TRY","price":"10","priceValidUntil":"2020-01-01"}}""")] // süresi dolmuş
    [InlineData("""{"@type":"Product","offers":[{"@type":"Offer","priceCurrency":"TRY","price":"10"},{"@type":"Offer","priceCurrency":"TRY","price":"12"}]}""")]
    public void UrunSayfasi_BelirsizFiyatReddedilir(string json) =>
        Assert.Null(MarketSearch.ParseProductPage("<script type=\"application/ld+json\">" + json + "</script>", Now));
}
