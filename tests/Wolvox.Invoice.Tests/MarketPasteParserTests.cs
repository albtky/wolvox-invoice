using Wolvox.Invoice.Api.Web;
using Xunit;

namespace Wolvox.Invoice.Tests;

public class MarketPasteParserTests
{
    private const string Searched = "Asus Vivobook 15 X1504VA-BQ5456 Intel Core 7 150U 8GB 512GB SSD";

    // Gerçek sayfa metinlerinden (2026-10-25) kısaltılmış örnekler
    private const string Trendyol = """
        Yarın Kargoda
        Asus Vivobook 15 X1504VA-BQ5456 Intel Core 7 150U 8GB 512GB SSD 15.6" FHD Freedos Dizüstü Bilgisayar
        4.0
        (2)
        Kargo Bedava
        300 TL Kupon
        Kargo Bedava
        30.799 TL
        Sepete Ekle
        Yarın Kargoda
        Asus Vivobook 15 X1504VA-NJ412 Intel Core i5 1335U 16GB 512GB SSD 15.6" Freedos Dizüstü Bilgisayar
        40.999 TL
        Sepete Ekle
        """;

    private const string N11 = """
        Asus Vivobook 15 X1504VA-BQ5456 Core 7 150U 8GB 512GB SSD 15.6" Freedos Taşınabilir Bilgisayar
        (1)
        30.940 TL
        SEPETTE
        29.393 TL
        ÜCRETSİZ KARGO
        """;

    private const string Hepsiburada = """
        Asus Vivobook 15 X1504VA-BQ5456 Intel Core 7 150U 8GB 512GB SSD 15.6" FHD Freedos Dizüstü Bilgisayar
        Ürün puanı 4.9, 14 değerlendirme
        4,9
        (14)
        Kampanya: Peşin fiyatına 6 x 7.283 TL
        Peşin fiyatına
        6 x
        7.283 TL
        43.699 TL
        Premium ile
        40.199 TL
        %1
        39.899 TL
        27700 - 33400 TL
        """;

    [Fact]
    public void Trendyol_AyniModelOnde_DigerModelUyariyla()
    {
        var items = MarketPasteParser.Parse(Trendyol, Searched);
        Assert.Equal(2, items.Count);
        Assert.Equal(30799m, items[0].PriceTry);
        Assert.True(items[0].Exact);
        Assert.Null(items[0].SpecNote);
        Assert.Equal(40999m, items[1].PriceTry);
        Assert.False(items[1].Exact);
    }

    [Fact]
    public void N11_SepettePriceAyrilir()
    {
        var o = Assert.Single(MarketPasteParser.Parse(N11, Searched));
        Assert.Equal(30940m, o.PriceTry);
        Assert.Equal(29393m, o.CartPriceTry);
        Assert.True(o.Exact);
    }

    [Fact]
    public void Hepsiburada_TaksitKuponAraliksizSonFiyat()
    {
        var o = Assert.Single(MarketPasteParser.Parse(Hepsiburada, Searched));
        Assert.Equal(43699m, o.PriceTry);   // 7.283 taksit, "Premium ile" koşullu fiyatlar ve 27700-33400 aralık fiyat sayılmaz
        Assert.Null(o.CartPriceTry);
    }

    [Fact]
    public void BellekFarkiUyarilir()
    {
        var items = MarketPasteParser.Parse(Trendyol, "Asus Vivobook 15 X1504VA-BQ5456 Core 7 16GB 1TB SSD");
        Assert.NotNull(items.First(i => i.PriceTry == 30799m).SpecNote);
    }

    [Fact]
    public void FiyatsizMetin_Bos() => Assert.Empty(MarketPasteParser.Parse("Merhaba dünya\nBu bir deneme sayfasıdır 123", Searched));

    [Theory]
    [InlineData("Asus Vivobook X1504VA-BQ5456 8GB", "X1504VABQ5456")]
    [InlineData("Samsung 16GB 1TB i7-1355U", null)]
    public void ModelKodu(string name, string? code) => Assert.Equal(code, MarketPasteParser.ModelCode(name));
}
