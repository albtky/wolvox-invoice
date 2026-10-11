using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.EInvoice;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Tests;

/// <summary>WOLVOX'ta elle kesilmiş gönderilmemiş faturayı EDM'ye taslak gönderme: ETTN, uygunluk kuralları, liste satırı.</summary>
public class WolvoxEdmSendTests
{
    private const string Db007 = @"C:\AKINSOFT\Wolvox9\Database_FB\007\2023\WOLVOX.FDB";
    private const string Db001 = @"C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB";

    [Fact]
    public void UuidV5_RfcTestVektoru()
    {
        var dns = new Guid("6ba7b810-9dad-11d1-80b4-00c04fd430c8");
        Assert.Equal(new Guid("2ed6657d-e927-568b-95e1-2665a8aea6a2"), WolvoxEdmSend.V5(dns, "www.example.com"));
    }

    [Fact]
    public void Uuid_Deterministik_SirketVeFaturayaOzel()
    {
        var a = WolvoxEdmSend.Uuid(Db007, 14042, null);
        Assert.Equal(a, WolvoxEdmSend.Uuid(Db007, 14042, null));
        Assert.Equal(a, WolvoxEdmSend.Uuid(Db007.ToLowerInvariant(), 14042, null));   // yol büyük/küçük harf duyarsız
        Assert.NotEqual(a, WolvoxEdmSend.Uuid(Db007, 14043, null));
        Assert.NotEqual(a, WolvoxEdmSend.Uuid(Db001, 14042, null));                   // aynı BLKODU başka şirkette çakışmaz
        Assert.Equal(5, (a.ToByteArray()[7] >> 4));                                   // sürüm 5
    }

    [Theory]
    [InlineData("dbc12c08-4635-4020-a137-081125b4e2f1")]
    [InlineData("  DBC12C08-4635-4020-A137-081125B4E2F1 ")]
    public void Uuid_WolvoxtakiGuidVarsaOnuKullanir(string existing) =>
        Assert.Equal(new Guid("dbc12c08-4635-4020-a137-081125b4e2f1"), WolvoxEdmSend.Uuid(Db007, 14038, existing));

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("bozuk-guid")]
    [InlineData("00000000-0000-0000-0000-000000000000")]
    public void Uuid_GuidYokVeyaGecersizse_Deterministik(string? existing) =>
        Assert.Equal(WolvoxEdmSend.Uuid(Db007, 14042, null), WolvoxEdmSend.Uuid(Db007, 14042, existing));

    private static Dictionary<string, object?> Ok() => new()
    {
        ["SILINDI"] = 0, ["IPTAL"] = 0, ["FATURA_TIPI"] = 1, ["FATURA_DURUMU"] = 1, ["EFATURA_KULLAN"] = 1, ["EFATURA_DURUM"] = 1, ["EFATURA_FATURANO"] = "",
    };

    [Fact]
    public void Uygunluk_GonderilmemisSatisFaturasiUygun() => Assert.Null(WolvoxEdmSend.Problem(Ok()));

    [Theory]
    [InlineData("SILINDI", 1, "silinmiş")]
    [InlineData("IPTAL", 1, "iptal")]
    [InlineData("FATURA_DURUMU", 5, "satış")]          // alış
    [InlineData("FATURA_DURUMU", 6, "satış")]          // alıştan iade
    [InlineData("FATURA_TIPI", 2, "satış")]
    [InlineData("EFATURA_KULLAN", 0, "kutusu")]
    [InlineData("EFATURA_DURUM", 2, "gönderilmiş")]    // WOLVOX'tan zaten gönderilmiş
    public void Uygunluk_KuralDisiReddedilir(string column, int value, string expectedPart)
    {
        var f = Ok();
        f[column] = value;
        Assert.Contains(expectedPart, WolvoxEdmSend.Problem(f), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Uygunluk_ResmiNumarasiOlanReddedilir()
    {
        var f = Ok();
        f["EFATURA_FATURANO"] = "YZ12026000000095";
        Assert.Contains("gönderilmiş", WolvoxEdmSend.Problem(f));
    }

    [Fact]
    public void ListeSatiri_GonderilmemisWolvoxFaturasi()
    {
        var w = new WolvoxWriteContextReader.SentInvoice(14042, "ESF000000698", new DateTime(2026, 10, 12, 1, 57, 39), "PR1600131", "Yaşar Yolasığmaz",
            100m, null, 1, null, null, null, "uzak", 1, false);
        var x = WebInvoiceService.FromWolvoxUnsent(w);
        Assert.Equal("WX-14042", x.ExternalId);
        Assert.Equal(WebInvoiceService.SourceWolvoxUnsent, x.Source);
        Assert.Equal(14042L, WebInvoiceService.WolvoxListId(x.ExternalId));
        Assert.Equal(new DateOnly(2026, 10, 12), x.InvoiceDate);
        Assert.Equal(100m, x.Total);
        Assert.Equal("ESF000000698", x.InvoiceNo);
        Assert.False(x.HasPdf);                          // EDM'de belge henüz yok
        Assert.Equal(1, x.WolvoxEInvoiceStatus);         // "gönderilecek"
        Assert.Null(x.EdmNo);
        Assert.Equal("TRY", x.DocumentCurrency);
    }

    [Fact]
    public void ListeSatiri_UsdBelgedeDolarToplami()
    {
        var w = new WolvoxWriteContextReader.SentInvoice(1, "A", DateTime.Today, "C", "Ad", 4000m, 80m, 2, null, null, null, null, 1, false);
        var x = WebInvoiceService.FromWolvoxUnsent(w);
        Assert.Equal("USD", x.DocumentCurrency);
        Assert.Equal(80m, x.TotalUsd);
    }
}
