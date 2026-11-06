using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Edm;
using Wolvox.Invoice.Edm.Generated;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// EDM numara üretemeyip yüklemeyi reddettiğinde (007, 31.10.2026 geriye tarihli e-Arşiv: "üretilen fatura numarası daha önce kullanılmış") hata iletisine eklenen
/// seri tanısı: istenen seri, EDM'nin <c>GetInvoiceSerial</c> listesi (son fatura tarihi / sıra), öneri; ayrıca sunucu sürümü ve arayüze giden hata biçimi.
/// </summary>
public class EdmSeriesDiagnosticsTests
{
    private static readonly DateTime Invoice = new(2026, 10, 31, 14, 20, 0);
    private static readonly DateTime Today = new(2026, 11, 6);

    private static INVOICESERIALLIST S(string code, DateTime? last = null, int? no = null, int year = 2026, string? type = null, string? source = null) => new()
    {
        INVOICESERIALCODE = code, YEAR = year, LASTINVOICEDATEUSED = last, LASTSERIALUSED = no, INVOİCESENDTYPE = type, SOURCESYSTEMNAME = source,
    };

    private static INVOICESERIALLIST[] Series() => new[]
    {
        S("YZA", new DateTime(2026, 11, 5), 87, type: "ELEKTRONIK"),
        S("YZC"),                                        // yeni tanımlanmış yan seri: hiç kullanılmamış
        S("YZ1", new DateTime(2026, 10, 30), 12),        // başka seri
        S("OLD", new DateTime(2025, 12, 31), 400, year: 2025),
    };

    // ---------- Describe ----------

    [Fact]
    public void Describe_SeriKodu_SonTarih_SonSira_YilFiltreli()
    {
        var text = EdmSeriesAdvisor.Describe(Series(), 2026);
        Assert.Contains("YZA (son fatura 05.11.2026, son sıra 87, tür ELEKTRONIK)", text);
        Assert.Contains("YZC (kullanım kaydı yok)", text);
        Assert.Contains("YZ1 (son fatura 30.10.2026, son sıra 12)", text);
        Assert.DoesNotContain("OLD", text);                           // başka yıl
        Assert.True(text.IndexOf("YZ1", StringComparison.Ordinal) < text.IndexOf("YZA", StringComparison.Ordinal));   // kod sırasıyla
    }

    [Fact]
    public void Describe_KaynakSistemYazilir_YilsizKayitDaDahil()
    {
        var text = EdmSeriesAdvisor.Describe(new[] { S("ABC", year: 0, source: "PORTAL") }, 2026);
        Assert.Contains("ABC (kullanım kaydı yok, kaynak PORTAL)", text);
    }

    [Fact]
    public void Describe_BosListe_AcikMetin()
    {
        Assert.Equal("2026 yılı için EDM'de seri bulunamadı", EdmSeriesAdvisor.Describe(Array.Empty<INVOICESERIALLIST>(), 2026));
        Assert.Equal("2026 yılı için EDM'de seri bulunamadı", EdmSeriesAdvisor.Describe(null, 2026));
        Assert.Equal("2026 yılı için EDM'de seri bulunamadı", EdmSeriesAdvisor.Describe(new[] { S("   ") }, 2026));   // kodsuz kayıt sayılmaz
    }

    [Fact]
    public void Describe_UstSinirdanFazlasi_KisaltilirVeSayilir()
    {
        var many = Enumerable.Range(0, EdmSeriesAdvisor.MaxListed + 3).Select(i => S("S" + i.ToString("D2"))).ToArray();
        var text = EdmSeriesAdvisor.Describe(many, 2026);
        Assert.Contains("S00", text);
        Assert.DoesNotContain("S" + EdmSeriesAdvisor.MaxListed.ToString("D2"), text);
        Assert.EndsWith("…(+3)", text);
    }

    // ---------- Advise ----------

    [Fact]
    public void Advise_IstenenSeriListedeYok()
    {
        var a = EdmSeriesAdvisor.Advise(Series(), "YZX", Invoice, "EDM_EARSIV_BACKDATE_SERIES");
        Assert.Contains("YZX serisi EDM'nin 2026 yılı seri listesinde görünmüyor", a);
        Assert.Contains("Tanımlar → Fatura Seri No", a);
    }

    [Fact]
    public void Advise_IstenenSeride_DahaIleriTarihliFaturaVar()
    {
        var list = new[] { S("YZC", new DateTime(2026, 11, 5), 3) };
        var a = EdmSeriesAdvisor.Advise(list, "YZC", Invoice, "EDM_EARSIV_BACKDATE_SERIES");
        Assert.Contains("YZC serisinde 05.11.2026 tarihli fatura var", a);
        Assert.Contains("31.10.2026 tarihli fatura", a);
        Assert.Contains("yeni bir yan seri tanımlayıp EDM_EARSIV_BACKDATE_SERIES değerini ona çevirin", a);
    }

    [Theory]
    [InlineData(null)]                 // hiç kullanılmamış
    [InlineData("2026-10-30")]         // daha eski tarih
    [InlineData("2026-10-31")]         // aynı gün: sorun değil
    public void Advise_IstenenSeriTarihBakimindanUygun(string? last)
    {
        var list = new[] { S("YZC", last is null ? null : DateTime.Parse(last, System.Globalization.CultureInfo.InvariantCulture), last is null ? null : 3) };
        var a = EdmSeriesAdvisor.Advise(list, "YZC", Invoice, "EDM_EARSIV_BACKDATE_SERIES");
        Assert.Contains("YZC serisi tarih bakımından uygun görünüyor", a);
        Assert.Contains("INVOICESERIAL_REQUESTED", a);   // alanı yok sayıyor olabilir uyarısı
    }

    [Fact]
    public void Advise_SeriKodu_BuyukKucukHarfDuyarsiz()
    {
        var a = EdmSeriesAdvisor.Advise(new[] { S("YZC") }, "yzc", Invoice, "K");
        Assert.Contains("tarih bakımından uygun görünüyor", a);
    }

    [Fact]
    public void Advise_SeriIstenmemis_UygunOlanlarOnerilir()
    {
        // YZA'da 05.11 var (uygun değil); YZC boş, YZ1 30.10 (ikisi uygun); OLD başka yıl
        var a = EdmSeriesAdvisor.Advise(Series(), null, Invoice, "EDM_EARSIV_BACKDATE_SERIES");
        Assert.Contains("uygun seri(ler): YZ1, YZC", a);
        Assert.DoesNotContain("YZA", a);
        Assert.DoesNotContain("OLD", a);
        Assert.Contains("EDM_EARSIV_BACKDATE_SERIES=<seri>", a);
        Assert.Contains("COMPANY_<kod>_", a);
    }

    [Fact]
    public void Advise_SeriIstenmemis_HicbiriUygunDegil()
    {
        var list = new[] { S("YZA", new DateTime(2026, 11, 5), 87), S("YZB", new DateTime(2026, 11, 2), 9) };
        var a = EdmSeriesAdvisor.Advise(list, null, Invoice, "K");
        Assert.Contains("31.10.2026 tarihini karşılayan seri yok", a);
        Assert.Contains("yeni yan seri tanımlayın", a);
    }

    // ---------- NotesAsync ----------

    [Fact]
    public async Task Notes_IstenenSeri_ListeVeOneri_YilGecirilir()
    {
        var askedYears = new List<int>();
        var notes = await EdmSeriesAdvisor.NotesAsync(y => { askedYears.Add(y); return Task.FromResult(Series()); }, eArchive: true, Invoice, Today, requested: "YZC");
        Assert.Equal(new[] { 2026 }, askedYears);
        Assert.Equal(3, notes.Length);
        Assert.Equal("EDM'den YZC serisi istendi (fatura 31.10.2026, geriye tarihli).", notes[0]);
        Assert.StartsWith("EDM serileri: ", notes[1]);
        Assert.Contains("YZA (son fatura 05.11.2026", notes[1]);
        Assert.Contains("YZC serisi tarih bakımından uygun görünüyor", notes[2]);
    }

    [Theory]
    [InlineData(true, "EDM_EARSIV_BACKDATE_SERIES")]
    [InlineData(false, "EDM_EFATURA_BACKDATE_SERIES")]
    public async Task Notes_GeriyeTarihli_SeriTanimsiz_HangiAnahtarYazilacakSoylenir(bool eArchive, string key)
    {
        var notes = await EdmSeriesAdvisor.NotesAsync(_ => Task.FromResult(Series()), eArchive, Invoice, Today, requested: null);
        Assert.Contains("İSTENMEDİ", notes[0]);
        Assert.Contains(key, notes[0]);
        Assert.Contains("COMPANY_<kod>_", notes[0]);
        Assert.Contains("uygun seri(ler): YZ1, YZC", notes[^1]);
    }

    [Fact]
    public async Task Notes_BugunkuFatura_SeriIstenmedigiAcikca()
    {
        var notes = await EdmSeriesAdvisor.NotesAsync(_ => Task.FromResult(Series()), true, Today.AddHours(9), Today, requested: null);
        Assert.Equal("EDM'den seri istenmedi (fatura tarihi bugün; EDM ana seriyi kendisi seçer).", notes[0]);
    }

    [Fact]
    public async Task Notes_ListeOkunamazsa_IstisnaFirlatmaz()
    {
        var notes = await EdmSeriesAdvisor.NotesAsync(_ => throw new InvalidOperationException("EDM kapalı"), true, Invoice, Today, "YZC");
        Assert.Equal(2, notes.Length);
        Assert.Contains("YZC serisi istendi", notes[0]);
        Assert.Equal("EDM seri listesi okunamadı (InvalidOperationException).", notes[1]);
        Assert.DoesNotContain("EDM kapalı", string.Join(" ", notes));   // ayrıntı (ileti) taşınmaz
    }

    [Fact]
    public async Task Notes_GorevHataliBitenseDeYutulur()
    {
        var notes = await EdmSeriesAdvisor.NotesAsync(_ => Task.FromException<INVOICESERIALLIST[]>(new TimeoutException()), true, Invoice, Today, null);
        Assert.Equal("EDM seri listesi okunamadı (TimeoutException).", notes[^1]);
    }

    [Fact]
    public async Task Notes_ListeGelmezse_ZamanAsimindaVazgecilir()
    {
        var never = new TaskCompletionSource<INVOICESERIALLIST[]>();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var notes = await EdmSeriesAdvisor.NotesAsync(_ => never.Task, true, Invoice, Today, "YZC", TimeSpan.FromMilliseconds(80));
        sw.Stop();
        Assert.Equal("EDM seri listesi zamanında gelmedi.", notes[^1]);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    // ---------- sürüm damgası ----------

    [Fact]
    public void AppVersion_VersionTxt_BomVeSatirSonuKirpilir()
    {
        var dir = Directory.CreateTempSubdirectory("kf-version-").FullName;
        try
        {
            File.WriteAllBytes(Path.Combine(dir, "VERSION.txt"), new byte[] { 0xEF, 0xBB, 0xBF }.Concat(System.Text.Encoding.UTF8.GetBytes("20261106-1929\r\n")).ToArray());
            Assert.Equal("20261106-1929", AppVersion.Read(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void AppVersion_DosyaYokYaDaUygunsuzsa_DerlemeSurumu()
    {
        var dir = Directory.CreateTempSubdirectory("kf-version-").FullName;
        try
        {
            var fallback = AppVersion.Read(dir);
            Assert.False(string.IsNullOrWhiteSpace(fallback));
            Assert.NotEqual("20261106-1929", fallback);
            File.WriteAllText(Path.Combine(dir, "VERSION.txt"), new string('x', 60));   // makul olmayan uzunluk: yok sayılır
            Assert.Equal(fallback, AppVersion.Read(dir));
            File.WriteAllText(Path.Combine(dir, "VERSION.txt"), "   \r\n");               // boş
            Assert.Equal(fallback, AppVersion.Read(dir));
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---------- arayüze giden hata biçimi ----------

    private const string Failure = "e-belge EDM adımı başarısız (FaultException`1: UUID= ID= faturası yüklenemedi (üretilen fatura numarası daha önce kullanılmış …)). Fatura WOLVOX'ta yazılı; UUID 456b94bb-eef8-4f95-bf4b-d67cc0cb36a3 ile EDM'de kontrol edilmeli.";

    [Fact]
    public void YenidenDene_EdmRetGerekcesi_HataOlarakDoner_TanilarUyaridaKalir()
    {
        var r = new Wolvox.Invoice.Api.InvoiceResponse { ExternalId = "WEB-1", Status = InvoiceStatus.EInvoicePending };
        r.Warnings.AddRange(new[] { Failure, "EDM'den YZC serisi istendi (fatura 31.10.2026, geriye tarihli).", "Sunucu sürümü: 20261106-1929." });
        WebInvoiceService.PromoteEdmFailure(r);
        Assert.Equal(new[] { Failure }, r.Errors);
        Assert.Equal(2, r.Warnings.Count);
        Assert.DoesNotContain(Failure, r.Warnings);
    }

    [Fact]
    public void YenidenDene_HataKoduVarsaYaDaTamamlandiysaDokunulmaz()
    {
        var withCode = new Wolvox.Invoice.Api.InvoiceResponse { Status = InvoiceStatus.EInvoicePending, ErrorCode = "EDM_RECORD_EXISTS" };
        withCode.Warnings.Add(Failure);
        WebInvoiceService.PromoteEdmFailure(withCode);
        Assert.Empty(withCode.Errors);

        var completed = new Wolvox.Invoice.Api.InvoiceResponse { Status = InvoiceStatus.Completed };
        completed.Warnings.Add(Failure);
        WebInvoiceService.PromoteEdmFailure(completed);
        Assert.Empty(completed.Errors);

        var hasErrors = new Wolvox.Invoice.Api.InvoiceResponse { Status = InvoiceStatus.EInvoicePending };
        hasErrors.Errors.Add("başka hata");
        hasErrors.Warnings.Add(Failure);
        WebInvoiceService.PromoteEdmFailure(hasErrors);
        Assert.Equal(new[] { "başka hata" }, hasErrors.Errors);
        Assert.Contains(Failure, hasErrors.Warnings);
    }

    [Fact]
    public void YenidenDene_EdmHatasiOlmayanUyarilarDegismez()
    {
        var r = new Wolvox.Invoice.Api.InvoiceResponse { Status = InvoiceStatus.EInvoicePending };
        r.Warnings.Add("EDM numara vermedi; WOLVOX'a geri yazılmadı.");
        WebInvoiceService.PromoteEdmFailure(r);
        Assert.Empty(r.Errors);
        Assert.Single(r.Warnings);
    }
}
