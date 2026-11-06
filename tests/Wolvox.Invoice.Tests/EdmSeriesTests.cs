using System.Xml.Serialization;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Processing;
using Wolvox.Invoice.Edm;
using Wolvox.Invoice.Edm.Generated;
using static Wolvox.Invoice.Tests.TestData;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Geriye tarihli fatura + EDM yan serisi (2026-11-06): ana seride daha ileri tarihli fatura varken EDM geriye tarihli faturaya numara veremez
/// ("üretilen fatura numarası daha önce kullanılmış"); şirket için tanımlı yan seri (007 e-Arşiv: YZC) LoadInvoice başlığında
/// <c>INVOICESERIAL_REQUESTED</c> ile istenir. Seri .env'de şirket başına (<c>COMPANY_007_EDM_EARSIV_BACKDATE_SERIES</c>).
/// </summary>
public class EdmSeriesTests
{
    private static readonly DateTime Today = new(2026, 11, 6);

    private static Dictionary<string, string> EdmEnv() => new()
    {
        ["EDM_API_URL"] = "https://akinsoftws.edmbilisim.com.tr/EFaturaEDM/EFaturaEDM.svc",
        ["EDM_API_ENV"] = "prod",
        ["EDM_API_USER"] = "kullanici",
        ["EDM_API_PASSWORD"] = "gizli-sifre",
        ["EDM_SEND_ENABLED"] = "true",
    };

    private static EdmOptions Options(string? eArchive = null, string? eInvoice = null) =>
        new(new Uri("https://akinsoftws.edmbilisim.com.tr/EFaturaEDM/EFaturaEDM.svc"), "k", "p", "prod", true, true, eArchive, eInvoice);

    // ---------- .env okuma ----------

    [Fact]
    public void Env_SeriYoksa_IkisiDeNull_EskiDavranis()
    {
        var o = EdmOptions.FromEnv(EdmEnv());
        Assert.Null(o.BackdateSeriesEArchive);
        Assert.Null(o.BackdateSeriesEInvoice);
        Assert.DoesNotContain("geriyeTarihliYanSeri", o.ToString());
    }

    [Theory]
    [InlineData("YZC", "YZC")]
    [InlineData("yzc", "YZC")]          // küçük harf büyütülür
    [InlineData("  YzC  ", "YZC")]      // boşluk kırpılır
    [InlineData("PB1", "PB1")]          // rakam kabul
    [InlineData("", null)]              // boş = tanımsız
    [InlineData("   ", null)]
    public void Env_SeriBicimi(string value, string? expected)
    {
        var env = EdmEnv();
        env["EDM_EARSIV_BACKDATE_SERIES"] = value;
        Assert.Equal(expected, EdmOptions.FromEnv(env).BackdateSeriesEArchive);
    }

    [Theory]
    [InlineData("YZ")]        // kısa
    [InlineData("YZCD")]      // uzun
    [InlineData("Y-C")]       // simge
    [InlineData("YZ C")]      // boşluk
    [InlineData("YZÇ")]       // Türkçe harf (EDM seri kodu ASCII)
    public void Env_GecersizSeri_AcikHata_AnahtarAdiyla(string value)
    {
        var env = EdmEnv();
        env["EDM_EFATURA_BACKDATE_SERIES"] = value;
        var ex = Assert.Throws<InvalidOperationException>(() => EdmOptions.FromEnv(env));
        Assert.Contains("EDM_EFATURA_BACKDATE_SERIES", ex.Message);
    }

    [Fact]
    public void Env_EArsivVeEFaturaAyriAyri()
    {
        var env = EdmEnv();
        env["EDM_EARSIV_BACKDATE_SERIES"] = "YZC";
        env["EDM_EFATURA_BACKDATE_SERIES"] = "YZ2";
        var o = EdmOptions.FromEnv(env);
        Assert.Equal("YZC", o.BackdateSeriesEArchive);
        Assert.Equal("YZ2", o.BackdateSeriesEInvoice);
        var text = o.ToString();
        Assert.Contains("eArşiv=YZC", text);
        Assert.Contains("eFatura=YZ2", text);
        Assert.DoesNotContain("gizli-sifre", text);   // özet şifre taşımaz
    }

    // ---------- hangi durumda seri istenir ----------

    [Fact]
    public void BugunkuFatura_SeriIstenmez()
    {
        var o = Options("YZC", "YZ2");
        Assert.Null(o.RequestedSeries(true, Today, Today));
        Assert.Null(o.RequestedSeries(false, Today, Today));
        Assert.Null(o.RequestedSeries(true, Today.AddHours(15), Today));   // saat farkı gün sayılmaz
    }

    [Theory]
    [InlineData(1)]
    [InlineData(6)]   // 31.10.2026: kullanıcının gördüğü hata
    [InlineData(7)]
    public void GeriyeTarihliFatura_BelgeTuruneGoreYanSeri(int daysBack)
    {
        var o = Options("YZC", "YZ2");
        var date = Today.AddDays(-daysBack);
        Assert.Equal("YZC", o.RequestedSeries(eArchive: true, date, Today));
        Assert.Equal("YZ2", o.RequestedSeries(eArchive: false, date, Today));
    }

    [Fact]
    public void GeriyeTarihli_AmaSeriTanimsiz_NullDoner_EskiDavranis()
    {
        var date = Today.AddDays(-3);
        Assert.Null(Options().RequestedSeries(true, date, Today));
        Assert.Null(Options(eArchive: "YZC").RequestedSeries(false, date, Today));   // e-Fatura için tanım yok
        Assert.Null(Options(eInvoice: "YZ2").RequestedSeries(true, date, Today));    // e-Arşiv için tanım yok
    }

    // ---------- LoadInvoice başlığı ----------

    private static string Xml(INVOICEHEADER h)
    {
        using var sw = new StringWriter();
        new XmlSerializer(typeof(INVOICEHEADER), new XmlRootAttribute("HEADER")).Serialize(sw, h);
        return sw.ToString();
    }

    [Fact]
    public void Baslik_IstenenSeriGonderilir()
    {
        var h = EdmReadClient.BuildHeader(eArchive: true, internetSale: null, requestedSeries: "YZC");
        Assert.Equal("YZC", h.INVOICESERIAL_REQUESTED);
        Assert.True(h.EARCHIVE);
        Assert.Contains("<INVOICESERIAL_REQUESTED>YZC</INVOICESERIAL_REQUESTED>", Xml(h));
    }

    [Theory]
    [InlineData("yzc", "YZC")]
    [InlineData(" YZC ", "YZC")]
    public void Baslik_SeriBuyukHarfVeKirpilmis(string given, string expected) =>
        Assert.Equal(expected, EdmReadClient.BuildHeader(true, null, given).INVOICESERIAL_REQUESTED);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Baslik_SeriYoksa_AlanHicGonderilmez(string? series)
    {
        var h = EdmReadClient.BuildHeader(true, null, series);
        Assert.Null(h.INVOICESERIAL_REQUESTED);
        Assert.DoesNotContain("INVOICESERIAL_REQUESTED", Xml(h));
    }

    [Fact]
    public void Baslik_EFatura_EArchiveYalse_SeriYineGider()
    {
        var h = EdmReadClient.BuildHeader(eArchive: false, null, "YZ2");
        Assert.False(h.EARCHIVE);
        Assert.Equal("YZ2", h.INVOICESERIAL_REQUESTED);
    }

    // ---------- şirket yalıtımı: 001'in serisi 007'ye geçmez ----------

    private static Dictionary<string, string> Companies()
    {
        var env = EdmEnv();
        env["COMPANIES"] = "001,007";
        env["DEFAULT_COMPANY"] = "001";
        env["COMPANY_007_EDM_API_USER"] = "kullanici007";
        env["COMPANY_007_EDM_API_PASSWORD"] = "sifre007";
        return env;
    }

    [Fact]
    public void Sirket_001Serisi_007yeMirasGecmez()
    {
        var env = Companies();
        env["EDM_EARSIV_BACKDATE_SERIES"] = "PBA";   // yalnızca 001'in
        var catalog = CompanyCatalog.FromEnv(env, @"C:\WolvoxInvoiceApi");
        Assert.Equal("PBA", EdmOptions.FromEnv(catalog.Default.Env).BackdateSeriesEArchive);
        var s007 = catalog.Find("007")!;
        Assert.False(s007.Env.ContainsKey("EDM_EARSIV_BACKDATE_SERIES"));
        Assert.Null(EdmOptions.FromEnv(s007.Env).BackdateSeriesEArchive);
    }

    [Fact]
    public void Sirket_007Serisi_YalnizcaOnekleVerilir_001eSizmaz()
    {
        var env = Companies();
        env["COMPANY_007_EDM_EARSIV_BACKDATE_SERIES"] = "YZC";
        var catalog = CompanyCatalog.FromEnv(env, @"C:\WolvoxInvoiceApi");
        Assert.Equal("YZC", EdmOptions.FromEnv(catalog.Find("007")!.Env).BackdateSeriesEArchive);
        Assert.Null(EdmOptions.FromEnv(catalog.Default.Env).BackdateSeriesEArchive);
    }

    [Fact]
    public void Sirket_IkisiAyriSeri_BirbirineKarismaz()
    {
        var env = Companies();
        env["EDM_EARSIV_BACKDATE_SERIES"] = "PBA";
        env["COMPANY_007_EDM_EARSIV_BACKDATE_SERIES"] = "YZC";
        var catalog = CompanyCatalog.FromEnv(env, @"C:\WolvoxInvoiceApi");
        Assert.Equal("PBA", EdmOptions.FromEnv(catalog.Default.Env).BackdateSeriesEArchive);
        Assert.Equal("YZC", EdmOptions.FromEnv(catalog.Find("007")!.Env).BackdateSeriesEArchive);
    }

    [Fact]
    public void TekSirket_SeriDogrudanOkunur()
    {
        var env = EdmEnv();
        env["EDM_EARSIV_BACKDATE_SERIES"] = "PBA";
        var catalog = CompanyCatalog.FromEnv(env, @"C:\WolvoxInvoiceApi");
        Assert.False(catalog.IsMulti);
        Assert.Equal("PBA", EdmOptions.FromEnv(catalog.Default.Env).BackdateSeriesEArchive);
    }

    // ---------- IntegrationOptions (yalnızca uyarı metni) ----------

    [Fact]
    public void IntegrationOptions_SeriHoshgorulu_GecersizseNull()
    {
        var env = new Dictionary<string, string> { ["EDM_EARSIV_BACKDATE_SERIES"] = " yzc ", ["EDM_EFATURA_BACKDATE_SERIES"] = "YZ-2" };
        var o = IntegrationOptions.FromEnv(env);
        Assert.Equal("YZC", o.EdmBackdateSeriesEArchive);
        Assert.Null(o.EdmBackdateSeriesEInvoice);   // geçersiz: burada sessiz, EdmOptions açık hata verir
        Assert.Null(IntegrationOptions.FromEnv(new Dictionary<string, string>()).EdmBackdateSeriesEArchive);
    }

    // ---------- önizleme uyarısı ----------

    private static async Task<ProcessingResult> Process(IntegrationOptions options, DateOnly invoiceDate)
    {
        using var store = SubmissionStore.OpenInMemory();
        var p = new InvoiceProcessor(options, store, new FakeCustomerLookup(), new FakeStockLookup(), () => new DateOnly(2026, 9, 29));
        var req = Request();
        req.Invoice.InvoiceDate = invoiceDate;
        return await p.ProcessAsync(req);
    }

    [Fact]
    public async Task Onizleme_GeriyeTarihli_YanSeriTanimliysaKendiligindenIstendigiSoylenir()
    {
        var r = await Process(new IntegrationOptions { EBelge = true, EdmBackdateSeriesEArchive = "YZC" }, new DateOnly(2026, 9, 25));
        var w = Assert.Single(r.Warnings, x => x.StartsWith("Geriye tarihli fatura (25.09.2026)", StringComparison.Ordinal));
        Assert.Contains("yan seri kendiliğinden istenir", w);
        Assert.Contains("e-Arşiv: YZC", w);
        Assert.DoesNotContain("e-Fatura", w);
    }

    [Fact]
    public async Task Onizleme_GeriyeTarihli_SeriTanimsizsaEskiMetin()
    {
        var r = await Process(new IntegrationOptions { EBelge = true }, new DateOnly(2026, 9, 25));
        var w = Assert.Single(r.Warnings, x => x.StartsWith("Geriye tarihli fatura (25.09.2026)", StringComparison.Ordinal));
        Assert.DoesNotContain("kendiliğinden", w);
        Assert.Contains("EDM'de gönderirken son fatura tarihi en geç 25.09.2026 olan bir seri seçilmeli.", w);
    }

    [Fact]
    public async Task Onizleme_EBelgeKapaliysa_SeriCumlesiYok()
    {
        var r = await Process(new IntegrationOptions { EBelge = false, EdmBackdateSeriesEArchive = "YZC" }, new DateOnly(2026, 9, 25));
        Assert.DoesNotContain(r.Warnings, x => x.Contains("kendiliğinden"));
    }

    [Fact]
    public async Task Onizleme_BugunkuFatura_GeriyeTarihliUyariYok()
    {
        var r = await Process(new IntegrationOptions { EBelge = true, EdmBackdateSeriesEArchive = "YZC" }, new DateOnly(2026, 9, 29));
        Assert.DoesNotContain(r.Warnings, x => x.Contains("Geriye tarihli"));
    }

    [Fact]
    public async Task Onizleme_IkiTurTanimliysaIkisiYazilir()
    {
        var r = await Process(new IntegrationOptions { EBelge = true, EdmBackdateSeriesEArchive = "YZC", EdmBackdateSeriesEInvoice = "YZ2" }, new DateOnly(2026, 9, 25));
        var w = Assert.Single(r.Warnings, x => x.Contains("kendiliğinden"));
        Assert.Contains("e-Arşiv: YZC", w);
        Assert.Contains("e-Fatura: YZ2", w);
    }
}
