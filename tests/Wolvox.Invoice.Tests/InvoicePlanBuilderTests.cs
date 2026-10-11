using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Invoice;
using static Wolvox.Invoice.Tests.TestData;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Beklenen değerler WOLVOX'un WEB test şirketinde kaydettiği referans fatura 16028'den
/// (TEST_CARI, 3 satır, KDV %1/%10/%20, kur $ 48.9889). compare-golden ile 277/277 kolon eşleşti.
/// </summary>
public class InvoicePlanBuilderTests
{
    private static readonly DateTime At = new(2026, 9, 29, 5, 40, 8, 801);

    private static readonly WolvoxSettings Settings = new(20m, "PRODOSMAGAZA", true, true, 1, true, 10, 4, 4);
    private static readonly InvoiceCounter SfCounter = new(22, "SF", 6, null, null, "A");
    private static readonly ExchangeRate Usd = new("$", 48.9008m, 48.9889m, new DateTime(2026, 9, 29, 4, 0, 39));

    private static readonly CustomerDetails TestCari = new(
        7197, "PBE1624", "TEST_CARI", "TEST", "CARI", null, "11111111111", "TEPECİK",
        "2623333333", "İZMİT", "KOCAELİ", "İZMİT", "TÜRKİYE", "test@test.com",
        true, "$", 1, 2, 1, 1, 1);

    private static readonly Dictionary<string, StockDetails> Stocks = new()
    {
        ["ST06042"] = new(12007, "ST06042", "TEST-STOK", "ADET", "PRODOSMAGAZA", true, "$", "V01"),
    };

    private static WritePlan Golden16028(ExchangeRate? rate = null, bool useRate = true)
    {
        var req = Request("GOLDEN-16028", Item(vat: 1), Item(vat: 10), Item(vat: 20));
        return InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter,
            useRate ? rate ?? Usd : null, At, "uzak"));
    }

    private static object? Lit(PlanRow row, string col) => Assert.IsType<Literal>(row.Columns[col]).Value;

    /// <summary>
    /// Şirket ayarı (AYAR.SF_KDV_DURUMU, BONUS_KULLAN): 001'de 0/0 → plana yazılmaz (001 davranışı değişmez); 007'de 1/1 → FATURA.KDV_DURUMU ve
    /// BONUS_ISLE 1 (007 referansları 14041/14038: 101 faturanın 100'ü 1/1).
    /// </summary>
    [Theory]
    [InlineData(0, false, false)]
    [InlineData(1, true, true)]
    public void SirketAyari_KdvDurumuVeBonusIsle(int vatStatus, bool useBonus, bool expectColumns)
    {
        var settings = Settings with { VatStatus = vatStatus, UseBonus = useBonus };
        var req = Request("T-007", Item(vat: 20));
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, settings, SfCounter, Usd, At, "uzak"));
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(expectColumns, f.Columns.ContainsKey("KDV_DURUMU"));
        Assert.Equal(expectColumns, f.Columns.ContainsKey("BONUS_ISLE"));
        if (expectColumns)
        {
            Assert.Equal(1, Lit(f, "KDV_DURUMU"));
            Assert.Equal(1, Lit(f, "BONUS_ISLE"));
        }
    }

    /// <summary>
    /// Satır adı (items[].description): stok kartı adı yer tutucu (007: ".") iken faturada görünen ad FATURAHR.STOK_ADI ve otomatik fatura açıklamasına
    /// girer; boşsa stok kartı adı (001 davranışı değişmez).
    /// </summary>
    [Fact]
    public void SatirAdi_StokAdinaTercih_BosKalirsaStokAdi()
    {
        var req = Request("T-AD", Item(vat: 20), Item(vat: 20));
        req.Items[0].Description = "  ASUS B900MF MASAÜSTÜ BİLGİSAYAR  ";
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter, Usd, At, "uzak"));
        var rows = plan.RowsOf("FATURAHR").ToList();
        Assert.Equal("ASUS B900MF MASAÜSTÜ BİLGİSAYAR", Lit(rows[0], "STOK_ADI"));
        Assert.Equal("TEST-STOK", Lit(rows[1], "STOK_ADI"));
        Assert.StartsWith("ASUS B900MF MASAÜSTÜ BİLGİSAYAR,TEST-STOK", (string)Lit(plan.RowsOf("FATURA").Single(), "ACIKLAMA")!);
    }

    [Fact]
    public void GeneratorSirasiVeAdetleri()
    {
        var gens = Golden16028().Generators.GroupBy(g => g.Generator).ToDictionary(g => g.Key, g => g.Count());
        Assert.Equal(new Dictionary<string, int>
        {
            ["FATURA_GEN"] = 1, ["SAYAC_SF_22_GEN"] = 1, ["FATURAHR_GEN"] = 3, ["FATURA_KDV_GEN"] = 3,
            ["FATURA_KUR_GEN"] = 1, ["STOKHR_GEN"] = 3, ["CARIHR_GEN"] = 1,
        }, gens);
    }

    [Fact]
    public void TabloBasinaSatirSayisi()
    {
        var plan = Golden16028();
        Assert.Single(plan.RowsOf("FATURA"));
        Assert.Equal(3, plan.RowsOf("FATURAHR").Count());
        Assert.Equal(3, plan.RowsOf("FATURA_KDV").Count());
        Assert.Single(plan.RowsOf("FATURA_KUR"));
        Assert.Equal(3, plan.RowsOf("STOKHR").Count());
        Assert.Single(plan.RowsOf("CARIHR"));
    }

    [Fact]
    public void FaturaNoSayactanBicimlenir()
    {
        var f = Golden16028().RowsOf("FATURA").Single();
        var no = Assert.IsType<DerivedValue>(f.Columns["FATURA_NO"]);
        Assert.Equal("008691", no.Compute(8691));
        Assert.Equal("A", Lit(f, "FATURA_SERI"));
        Assert.Equal(22L, Lit(f, "BLSAYACKODU"));
        Assert.Equal("PBE2021000006341", new InvoiceCounter(23, "ESF", 9, "PBE2021", null, null).Format(6341));
        Assert.Equal("PBA000002634", new InvoiceCounter(43, "EASF", 9, "PBA", null, null).Format(2634));
    }

    [Fact]
    public void BaslikToplamlari_KpbVeDvz()
    {
        var f = Golden16028().RowsOf("FATURA").Single();
        Assert.Equal(300m, Lit(f, "TOPLAM_ALT_KPB"));
        Assert.Equal(31m, Lit(f, "TOPLAM_KDV_KPB"));
        Assert.Equal(331m, Lit(f, "TOPLAM_GENEL_KPB"));
        // Başlık döviz toplamları = satır başına 4 haneye yuvarlanmış değerlerin toplamı
        Assert.Equal(6.1239m, Lit(f, "TOPLAM_ALT_DVZ"));
        Assert.Equal(0.6328m, Lit(f, "TOPLAM_KDV_DVZ"));
        Assert.Equal(6.7567m, Lit(f, "TOPLAM_GENEL_DVZ"));
        Assert.Equal("TEST-STOK,TEST-STOK,TEST-STOK", Lit(f, "ACIKLAMA"));
        Assert.Equal("11111111111", Lit(f, "VERGI_NO")); // VKN yoksa TCKN
        Assert.Equal("TEST CARI", Lit(f, "ADI_SOYADI"));
        Assert.Equal(1, Lit(f, "EFATURA_DURUM"));
    }

    /// <summary>ACIKLAMA VARCHAR(100): uzun stok adları birleşince kolona sığacak şekilde kesilir (aksi halde yazım reddedilir).</summary>
    [Fact]
    public void OtomatikAciklama_KolonUzunlugunaSigar()
    {
        var longName = "128 GB USB 3.2 METAL BELLEK TYPE C + TYPE A / SSD DISK UZUN URUN ADI";   // 68 karakter
        var stocks = new Dictionary<string, StockDetails> { ["ST06042"] = Stocks["ST06042"] with { Name = longName } };
        var req = Request("UZUN-ACIKLAMA", Item(vat: 20), Item(vat: 20));
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, stocks, Settings, SfCounter, Usd, At, "uzak"));
        var expected = (longName + "," + longName)[..InvoicePlanBuilder.DescriptionMaxLength];
        Assert.Equal(expected, Lit(plan.RowsOf("FATURA").Single(), "ACIKLAMA"));
        Assert.All(plan.RowsOf("STOKHR"), r => Assert.Equal(expected, Lit(r, "ACIKLAMA")));
        Assert.Equal(expected, Lit(plan.RowsOf("CARIHR").Single(), "ACIKLAMA"));
        Assert.Equal(longName, Lit(plan.RowsOf("FATURAHR").First(), "STOK_ADI"));   // satırdaki ad 250'ye sığar, kesilmez
    }

    [Fact]
    public void SatirDovizDegerleriYuvarlanmaz()
    {
        var hr1 = Golden16028().RowsOf("FATURAHR").First();
        // WOLVOX DOUBLE saklıyor; decimal hesapla 15. hanede fark olabilir → 12 hane karşılaştır.
        Assert.Equal(2.041278738653m, Math.Round((decimal)Lit(hr1, "DVZ_FIYATI")!, 12));
        Assert.Equal(2.061691526040m, Math.Round((decimal)Lit(hr1, "DVZ_KDVLI_TUTAR")!, 12));
        Assert.Equal("V01", Lit(hr1, "BIRIMLER"));
    }

    [Fact]
    public void BaglantiDegerleriFaturaIdsindenTuretilir()
    {
        var plan = Golden16028();
        var sh = plan.RowsOf("STOKHR").First();
        Assert.Equal("FT_16028", Assert.IsType<DerivedValue>(sh.Columns["ENTEGRASYON"]).Compute(16028));
        var ch = plan.RowsOf("CARIHR").Single();
        Assert.Equal("FTO_16028", Assert.IsType<DerivedValue>(ch.Columns["ENTEGRASYON"]).Compute(16028));
        Assert.Equal(331m, Lit(ch, "KPB_BTUT"));
        Assert.Equal(6.7567m, Lit(ch, "DVZ_BTUT"));
        Assert.Equal(9, Lit(ch, "ISLEM_TURU"));
    }

    [Fact]
    public void TriggerKolonlariPlandaYok()
    {
        var plan = Golden16028();
        Assert.All(plan.RowsOf("STOKHR"), r => Assert.DoesNotContain("KPB_CMIK_M", r.Columns.Keys));
        Assert.DoesNotContain("DVZ_BTUT2", plan.RowsOf("CARIHR").Single().Columns.Keys);
    }

    private static WritePlan Build(Wolvox.Invoice.Core.Invoice.InvoiceRequest req, bool tracking = true, string? cash = null) =>
        InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter, Usd, At, "uzak", tracking, cash));

    /// <summary>Referans 16030: kapalı fatura → CARIHR tahsilat (FTK_, ISLEM_TURU=3, KPB_ATUT) + KASAHR (KPB_GLTUT, BLCHKODU).</summary>
    [Fact]
    public void KapaliFatura_TahsilatVeKasaHareketi()
    {
        var req = Request("CLOSED-1", Item(qty: 3, price: 33.335m, vat: 10));
        req.Invoice.Closed = true;
        var plan = Build(req, tracking: false, cash: "PRODOS");

        var chs = plan.RowsOf("CARIHR").ToList();
        Assert.Equal(2, chs.Count);
        var tahsilat = chs[1];
        Assert.Equal("FTK_16030", Assert.IsType<DerivedValue>(tahsilat.Columns["ENTEGRASYON"]).Compute(16030));
        Assert.Equal(3, Lit(tahsilat, "ISLEM_TURU"));
        Assert.Equal(110.0055m, Lit(tahsilat, "KPB_ATUT"));
        Assert.Equal("PRODOS", Lit(tahsilat, "KASA_ADI"));

        var kasa = Assert.Single(plan.RowsOf("KASAHR"));
        Assert.Equal(110.0055m, Lit(kasa, "KPB_GLTUT"));
        Assert.Equal(27015L, Assert.IsType<DerivedValue>(kasa.Columns["BLCHKODU"]).Compute(27015));
        Assert.Contains(plan.Generators, g => g.Generator == "KASAHR_GEN");
        Assert.Equal(2, plan.Generators.Count(g => g.Generator == "CARIHR_GEN"));
    }

    /// <summary>Referans 16032: dövizli kapalı fatura → tahsilat/kasa DVZ = round4(120 / 49.0013) = 2.4489.</summary>
    [Fact]
    public void DovizliKapaliFatura_TahsilatDovizTutari()
    {
        var req = Request("CLOSED-USD", Item(price: 100, vat: 20));
        req.Invoice.Closed = true;
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter,
            new ExchangeRate("$", 48.9131m, 49.0013m, At), At, "uzak", true, "PRODOS"));
        var tahsilat = plan.RowsOf("CARIHR").ElementAt(1);
        Assert.Equal(2.4489m, Lit(tahsilat, "DVZ_ATUT"));
        Assert.Equal("$", Lit(tahsilat, "DOVIZ_BIRIMI"));
        Assert.Equal(2.4489m, Lit(plan.RowsOf("KASAHR").Single(), "DVZ_GLTUT"));
    }

    [Fact]
    public void KapaliFaturaKasaAdiOlmadanUretilmez()
    {
        var req = Request("CLOSED-2");
        req.Invoice.Closed = true;
        Assert.Throws<InvalidOperationException>(() => Build(req));
    }

    /// <summary>Referans 16030: dövizsiz fatura → DOVIZ_KULLAN=0, döviz alanları yok, FATURA_KUR yine yazılır.</summary>
    [Fact]
    public void DovizsizFatura_DovizAlanlariYazilmaz()
    {
        var plan = Build(Request("TL-1"), tracking: false);
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(0, Lit(f, "DOVIZ_KULLAN"));
        Assert.Equal(0m, Lit(f, "TOPLAM_GENEL_DVZ")); // WOLVOX dövizsiz faturada 0 yazıyor (NULL değil)
        Assert.Equal(0m, Lit(f, "HESAPLANAN_KDV_DVZ"));
        Assert.DoesNotContain("DVZ_FIYATI", plan.RowsOf("FATURAHR").Single().Columns.Keys);
        Assert.DoesNotContain("DOVIZ_KULLAN", plan.RowsOf("STOKHR").Single().Columns.Keys);
        Assert.Single(plan.RowsOf("FATURA_KUR"));
    }

    /// <summary>Referans 16031: %10 fatura iskontosu → cari iskontosu alanları; senaryo TICARI=2; harcama birimi VKN.</summary>
    [Fact]
    public void FaturaIskontosu_CariIskontosuAlanlarina_SenaryoVeHarcamaBirimi()
    {
        var req = Request("DISC-1", Item(price: 100, vat: 20));
        req.Invoice.DiscountRate = 10;
        req.Invoice.Scenario = "TICARI";
        req.Invoice.SpendingUnitTaxNumber = ValidVkn;
        var plan = Build(req);

        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(1, Lit(f, "ISK_KUL_CARI"));
        Assert.Equal(10m, Lit(f, "ISK_ORAN_CARI"));
        Assert.Equal(10m, Lit(f, "ISK_TUTAR_CARI"));
        Assert.Equal(10m, Lit(f, "TOPLAM_ISK_STOK"));
        Assert.Equal(10m, Lit(f, "TOPLAM_ISK_YUZDESI"));
        Assert.Equal(90m, Lit(f, "TOPLAM_ARA_KPB"));
        Assert.Equal(108m, Lit(f, "TOPLAM_GENEL_KPB"));
        Assert.Equal(2, Lit(f, "EFATURA_SENARYO"));
        Assert.Equal(ValidVkn, Lit(f, "EFATURA_HBIRIMI_VERGINO"));

        var hr = plan.RowsOf("FATURAHR").Single();
        Assert.Equal(10m, Lit(hr, "ISK_TUTAR_CARI"));
        Assert.Equal(90m, Lit(hr, "ISK_SNTUTAR_CARI"));
        Assert.DoesNotContain("ISK_TUTAR_1", hr.Columns.Keys);
    }

    [Fact]
    public void FaturaNotuAciklama2AlaninaYazilir()
    {
        var req = Request("NOTE-1");
        req.Invoice.Description = "X CARİNİN ALDIĞI ÜRÜNLERE İSTİNADEN DÜZENLENMİŞTİR.";
        var f = Build(req).RowsOf("FATURA").Single();
        Assert.Equal("X CARİNİN ALDIĞI ÜRÜNLERE İSTİNADEN DÜZENLENMİŞTİR.", Lit(f, "ACIKLAMA_2"));
        Assert.Equal("TEST-STOK", Lit(f, "ACIKLAMA")); // otomatik açıklama korunur
    }

    [Fact]
    public void AyniGunFatura_KayitTarihiFaturaAniIleAyni()
    {
        var plan = Golden16028();
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(At, Lit(f, "TARIHI"));
        Assert.Equal(At, Lit(f, "KAYIT_TARIHI"));
        Assert.Equal(At.Date, Lit(f, "VADESI"));
        Assert.DoesNotContain(plan.Warnings, w => w.Contains("geriye tarihli"));
    }

    /// <summary>Production geçmişi (docs/schema/backdated-invoices-web-raw.txt): TARIHI = fatura günü + kayıt saati, KAYIT_TARIHI = kayıt anı, VADESI = kayıt günü.</summary>
    [Fact]
    public void GeriyeTarihliFatura_TarihKayitVeVade()
    {
        var recorded = new DateTime(2026, 10, 1, 14, 20, 30, 123);
        var invoiceAt = new DateTime(2026, 9, 28, 14, 20, 30, 123);
        var req = Request("BACK-1", Item(price: 100, vat: 20));
        req.Invoice.Closed = true;
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter, Usd, invoiceAt, "uzak", true, "PRODOS", recorded));

        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(invoiceAt, Lit(f, "TARIHI"));
        Assert.Equal(recorded, Lit(f, "KAYIT_TARIHI"));
        Assert.Equal(recorded.Date, Lit(f, "VADESI"));

        var sh = plan.RowsOf("STOKHR").Single();
        Assert.Equal(new DateTime(2026, 9, 28, 14, 20, 30), Lit(sh, "TARIHI"));
        Assert.Equal(new DateTime(2026, 10, 1, 14, 20, 30), Lit(sh, "KAYIT_TARIHI"));

        var (borc, tahsilat) = (plan.RowsOf("CARIHR").ElementAt(0), plan.RowsOf("CARIHR").ElementAt(1));
        Assert.Equal(new DateTime(2026, 9, 28, 14, 20, 30), Lit(borc, "TARIHI"));
        Assert.Equal(recorded.Date, Lit(borc, "VADESI"));
        Assert.Equal(invoiceAt, Lit(tahsilat, "TARIHI"));
        Assert.Equal(invoiceAt.Date, Lit(tahsilat, "VADESI"));
        Assert.Equal(recorded, Lit(tahsilat, "KAYIT_TARIHI"));
        Assert.Equal(new DateTime(2026, 10, 1, 14, 20, 30), Lit(plan.RowsOf("KASAHR").Single(), "KAYIT_TARIHI"));

        Assert.Contains(plan.Warnings, w => w.Contains("3 gün geriye tarihli") && w.Contains("EDM"));
    }

    [Fact]
    public void FaturaTarihiKayittanSonraOlamaz()
    {
        var req = Request("FWD-1");
        Assert.Throws<InvalidOperationException>(() => InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter, Usd, At.AddDays(1), "uzak", RecordTime: At)));
    }

    [Fact]
    public void FaturaZamani_IstekTarihiVeKayitSaati()
    {
        var now = new DateTime(2026, 10, 1, 9, 15, 0, 500);
        var req = Request("T-1");
        Assert.Equal(now, InvoiceWriteService.InvoiceTime(req, now));                       // tarih yok → şimdi
        req.Invoice.InvoiceDate = new DateOnly(2026, 10, 1);
        Assert.Equal(now, InvoiceWriteService.InvoiceTime(req, now));                       // bugün → şimdi
        req.Invoice.InvoiceDate = new DateOnly(2026, 9, 26);
        Assert.Equal(new DateTime(2026, 9, 26, 9, 15, 0, 500), InvoiceWriteService.InvoiceTime(req, now));
    }

    /// <summary>
    /// Referans 16041 (WOLVOX, e-Arşiv kutusu işaretli, sayaç 43, kur 49.0184): iskonto 4 haneye yuvarlanır (5.0003),
    /// döviz birim fiyatı 3 haneye (0.68 / 0.253), döviz tutarları yuvarlanmış fiyattan. compare-golden 226/226.
    /// </summary>
    [Fact]
    public void EBelge_YuvarlamaVeKutu_16041()
    {
        var req = Request("EB-16041", Item(qty: 3, price: 33.335m, vat: 10, disc: 5), Item(qty: 2.5m, price: 12.40m, vat: 20));
        var calc = InvoiceCalculator.Calculate(req, eBelgeRounding: true);
        Assert.Equal(5.0003m, calc.Lines[0].LineDiscount);
        Assert.Equal(95.0047m, calc.Lines[0].Net);
        Assert.Equal(141.7052m, calc.GrandTotal);

        var easf = new InvoiceCounter(43, "EASF", 9, "PBA", null, null);
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, calc, TestCari, Stocks, Settings, easf, new ExchangeRate("$", 48.9303m, 49.0184m, At), At, "uzak", EBelge: true));
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(1, Lit(f, "EFATURA_KULLAN"));
        Assert.Equal(1, Lit(f, "YUVARLAMA_KULLAN"));
        Assert.Equal(2.6725m, Lit(f, "TOPLAM_ALT_DVZ"));
        Assert.Equal(0.102m, Lit(f, "TOPLAM_ISK_DVZ"));
        Assert.Equal(0.3203m, Lit(f, "TOPLAM_KDV_DVZ"));
        Assert.Equal(2.8908m, Lit(f, "TOPLAM_GENEL_DVZ"));

        var hr = plan.RowsOf("FATURAHR").ToList();
        Assert.Equal(0.68m, Lit(hr[0], "DVZ_FIYATI"));
        Assert.Equal(1.938m, Lit(hr[0], "DVZ_IND_TUTAR"));
        Assert.Equal(0.253m, Lit(hr[1], "DVZ_FIYATI"));
        Assert.Equal(0.6325m, Lit(hr[1], "DVZ_ARA_TUTAR"));
        Assert.Equal(2.8908m, Lit(plan.RowsOf("CARIHR").Single(), "DVZ_BTUT"));
    }

    /// <summary>
    /// Referans 16016 → PBE2026000000423 (USD belge): EFATURA_HESAP 2, elle girilen kur alış = satış = 48.878,
    /// TL 9012.5 → döviz fiyat 184.388 (3 hane), 16 adet → 2950.208 $. compare-golden: para birimi ve kur alanları eşleşti.
    /// </summary>
    [Fact]
    public void UsdBelge_16016()
    {
        var req = Request("USD-16016", Item(qty: 16, price: 9012.5m, vat: 20));
        req.Invoice.DocumentCurrency = "USD";
        var calc = InvoiceCalculator.Calculate(req, eBelgeRounding: true);
        var esf = new InvoiceCounter(23, "ESF", 9, "PBE2021", null, null);
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, calc, TestCari, Stocks, Settings, esf, new ExchangeRate("$", 48.878m, 48.878m, At), At, "uzak", EBelge: true, DocumentCurrency: "USD"));
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(2, Lit(f, "EFATURA_HESAP"));
        Assert.Equal(2950.208m, Lit(f, "TOPLAM_ALT_DVZ"));
        Assert.Equal(3540.2496m, Lit(f, "TOPLAM_GENEL_DVZ"));
        var hr = plan.RowsOf("FATURAHR").Single();
        Assert.Equal(184.388m, Lit(hr, "DVZ_FIYATI"));
        Assert.Equal(48.878m, Lit(hr, "DOVIZ_ALIS"));
        Assert.Equal(48.878m, Lit(hr, "DOVIZ_SATIS"));
        Assert.Equal(48.878m, Lit(plan.RowsOf("FATURA_KUR").Single(), "DOVIZ_ALIS"));

        // TL belge (varsayılan): EFATURA_HESAP 1
        var tl = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, calc, TestCari, Stocks, Settings, esf, new ExchangeRate("$", 48.7901m, 48.878m, At), At, "uzak", EBelge: true));
        Assert.Equal(1, Lit(tl.RowsOf("FATURA").Single(), "EFATURA_HESAP"));
    }

    /// <summary>Referans 16046 (WOLVOX alıştan iade, e-Arşiv): compare-golden 150/150.</summary>
    [Fact]
    public void AlistanIade_16046()
    {
        var req = Request("RET-16046", Item(price: 100, vat: 20));
        req.Invoice.Type = "PURCHASE_RETURN";
        req.Invoice.ReturnOf = new ReturnReference { InvoiceNo = "YZA2026000000001", InvoiceDate = new DateOnly(2026, 9, 28) };
        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req, eBelgeRounding: true), TestCari, Stocks, Settings,
            new InvoiceCounter(43, "EASF", 9, "PBA", null, null), Usd, At, "uzak", EBelge: true));
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(6, Lit(f, "FATURA_DURUMU"));
        Assert.Equal("IADE", Lit(f, "EFATURA_TIPI"));
        Assert.Equal(6, Lit(plan.RowsOf("CARIHR").Single(), "FATURA_DURUMU"));
        Assert.Equal(1, Lit(plan.RowsOf("STOKHR").Single(), "IADE"));
        var ref1 = plan.RowsOf("FATURA_TEVKIFAT_IADE").Single();
        Assert.Equal("YZA2026000000001", Lit(ref1, "EVRAK_NO"));
        Assert.Equal(new DateTime(2026, 9, 28), Lit(ref1, "TARIHI"));
        Assert.Contains(plan.Generators, g => g.Generator == "FATURA_TEVKIFAT_IADE_GEN");

        var sale = Golden16028();   // satışta iade alanları yok
        Assert.Empty(sale.RowsOf("FATURA_TEVKIFAT_IADE"));
        Assert.DoesNotContain("IADE", sale.RowsOf("STOKHR").First().Columns.Keys);
    }

    [Fact]
    public void EBelge_YuvarlanmamisIskontoReddedilir()
    {
        var req = Request("EB-X", Item(qty: 3, price: 33.335m, vat: 10, disc: 5));
        Assert.Throws<InvalidOperationException>(() => InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            req, InvoiceCalculator.Calculate(req), TestCari, Stocks, Settings, SfCounter, Usd, At, "uzak", EBelge: true)));
    }

    [Fact]
    public void KurYoksaDovizAlanlariYazilmazVeUyariVerilir()
    {
        var plan = Golden16028(useRate: false);
        Assert.Empty(plan.RowsOf("FATURA_KUR"));
        Assert.DoesNotContain("DVZ_FIYATI", plan.RowsOf("FATURAHR").First().Columns.Keys);
        Assert.Contains(plan.Warnings, w => w.Contains("kuru bulunamadı"));
    }
}
