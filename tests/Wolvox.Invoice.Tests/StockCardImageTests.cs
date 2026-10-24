using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Cards;

namespace Wolvox.Invoice.Tests;

/// <summary>Stok kartı: "Web'de görünsün" kutusu ve resim (doğrulama + WOLVOX plan alanları). WOLVOX'a dokunmaz.</summary>
public class StockCardImageTests
{
    private static readonly IReadOnlySet<decimal> Vat = new HashSet<decimal> { 0, 1, 10, 20 };
    private static readonly byte[] Jpeg = [0xFF, 0xD8, 0xFF, 0xE0, 0, 0x10, (byte)'J', (byte)'F'];
    private static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0];

    private static StockCardRequest Req(string? image = null, bool web = false) =>
        new() { Name = "DENEME", PriceCurrency = "TRY", VatRate = 20m, WebVisible = web, ImageBase64 = image };

    [Fact]
    public void Resim_JpegVePng_UzantiIcerikten_DataUrlKabul()
    {
        var (jpg, e1) = CardValidator.Stock(Req(Convert.ToBase64String(Jpeg)), Vat);
        Assert.Empty(e1);
        Assert.Equal("jpg", jpg!.ImageExtension);
        var (png, e2) = CardValidator.Stock(Req("data:image/png;base64," + Convert.ToBase64String(Png)), Vat);
        Assert.Empty(e2);
        Assert.Equal(("png", Png.Length), (png!.ImageExtension, png.ImageBytes!.Length));
    }

    [Fact]
    public void Resim_GecersizIcerikBuyukVeBozukReddedilir()
    {
        Assert.Contains("JPEG ya da PNG", CardValidator.Stock(Req(Convert.ToBase64String("<html>x</html>"u8.ToArray())), Vat).Errors.Single());
        Assert.Contains("geçersiz", CardValidator.Stock(Req("###"), Vat).Errors.Single());
        var big = new byte[CardValidator.ImageMaxBytes + 1]; Jpeg.CopyTo(big, 0);
        Assert.Contains("3 MB", CardValidator.Stock(Req(Convert.ToBase64String(big)), Vat).Errors.Single());
    }

    [Fact]
    public void ResimYoksa_KartResimsizVeWebFlagiTasinir()
    {
        var (card, errors) = CardValidator.Stock(Req(web: true), Vat);
        Assert.Empty(errors);
        Assert.Equal((true, null), (card!.WebVisible, card.ImageBytes));
    }

    private static readonly CardSettings Settings = new("PRODOSMAGAZA", "ADET", 0, 0, 0, 0, 0, 0);
    private static readonly InvoiceCounter Counter = new(12, "ST", 5, "ST", null, null);

    [Fact]
    public void Plan_WebdeGorunsunVeResimYolu_StokSatirinaYazilir_YoksaYazilmaz()
    {
        var card = CardValidator.Stock(Req(web: true), Vat).Card!;
        var withBoth = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(card, Settings, Counter, new DateTime(2026, 10, 24), "u", @"\\SRV\Resim\stok-1.jpg")).RowsOf("STOK").Single();
        Assert.Equal(1, ((Literal)withBoth.Columns["WEBDE_GORUNSUN"]).Value);
        Assert.Equal(@"\\SRV\Resim\stok-1.jpg", ((Literal)withBoth.Columns["RESIM_YOLU"]).Value);
        var plain = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(CardValidator.Stock(Req(), Vat).Card!, Settings, Counter, new DateTime(2026, 10, 24), "u")).RowsOf("STOK").Single();
        Assert.False(plain.Columns.ContainsKey("WEBDE_GORUNSUN"));
        Assert.False(plain.Columns.ContainsKey("RESIM_YOLU"));
    }
}
