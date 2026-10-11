using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Cards;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Cari / stok kartı (Kolay Fatura "Cari ekle" / "Stok ekle"). Beklenen değerler WOLVOX'un WEB'de açtığı referans kartlardan:
/// CARI 7195 / 7196 (VKN), STOK 12007 (fiyatsız), 12006 (8 fiyat satırı). card-plan --golden: 7195 31/32 (WEB_USER_PASSW bilinçli),
/// 12007 28/28, 12006 100/101 (WEBDE_GORUNSUN kullanıcının seçimi).
/// </summary>
public class CardTests
{
    private static readonly DateTime Now = new(2026, 10, 6, 22, 15, 3);
    private static readonly CardSettings Settings = new("PRODOSMAGAZA", "ADET", 1, 3m, 3m, 1, 1, 1, "0");
    private static readonly InvoiceCounter CariCounter = new(1, "CR", 4, "PBE", null, null);
    private static readonly InvoiceCounter StokCounter = new(12, "ST", 5, "ST", null, null);
    private static readonly HashSet<decimal> Vat = new() { 0m, 1m, 10m, 20m };

    private static CustomerCardRequest Firma(Action<CustomerCardRequest>? edit = null)
    {
        var r = new CustomerCardRequest
        {
            Name = "  Örnek   Yazılım  A.Ş. ", TaxNumber = ValidVkn, TaxOffice = "tepecik", Address = "Kemalpaşa Mah.\nAtatürk Cad. No: 5",
            City = "kocaeli", District = "izmit", Phone = "+90 (262) 333 33 33", Email = " Info@Ornek.COM ",
        };
        edit?.Invoke(r);
        return r;
    }

    /// <summary>Kontrol hanesi tutan VKN (TaxIdValidator algoritmasıyla üretildi).</summary>
    private static readonly string ValidVkn = MakeVkn("123456789");

    private static string MakeVkn(string first9)
    {
        for (var d = 0; d <= 9; d++)
            if (Wolvox.Invoice.Core.Validation.TaxIdValidator.IsValidVkn(first9 + d)) return first9 + d;
        throw new InvalidOperationException();
    }

    private static object? Lit(PlanRow row, string col) => Assert.IsType<Literal>(row.Columns[col]).Value;

    [Fact]
    public void Cari_TurkceBuyukHarf_TelefonRakam_EpostaKucuk()
    {
        var (c, errors) = CardValidator.Customer(Firma());
        Assert.Empty(errors);
        Assert.Equal("Örnek Yazılım A.Ş.", c!.Name);
        Assert.Equal("TEPECİK", c.TaxOffice);       // i → İ (tr-TR)
        Assert.Equal("KOCAELİ", c.City);
        Assert.Equal("İZMİT", c.District);
        Assert.Equal("Kemalpaşa Mah. Atatürk Cad. No: 5", c.Address);   // satır sonu → boşluk
        Assert.Equal("2623333333", c.Phone);        // TEST_CARI biçimi
        Assert.Equal("info@ornek.com", c.Email);
        Assert.Equal(ValidVkn, c.TaxNumber);
        Assert.Null(c.TcNumber);
        Assert.Null(c.EInvoiceUsage);               // otomatik (GİB listesi)
    }

    [Theory]
    [InlineData("12345", "10 hane")]
    [InlineData("1234567891", "VKN kontrol hanesi")]
    public void Cari_GecersizVergiNo(string tax, string expected)
    {
        var (c, errors) = CardValidator.Customer(Firma(r => r.TaxNumber = tax));
        Assert.Null(c);
        Assert.Contains(errors, e => e.Contains(expected));
    }

    [Fact]
    public void Cari_ZorunluAlanlar()
    {
        var (c, errors) = CardValidator.Customer(new CustomerCardRequest { TaxNumber = ValidVkn });
        Assert.Null(c);
        foreach (var f in new[] { "ünvanı", "Vergi dairesi", "Adres", "İl", "İlçe" })
            Assert.Contains(errors, e => e.Contains(f));
    }

    [Fact]
    public void Cari_TcknAdSoyadAyrilir()
    {
        var (c, errors) = CardValidator.Customer(Firma(r => { r.Name = "Ali Veli Yılmaz"; r.TaxNumber = "10000000146"; }));
        Assert.Empty(errors);
        Assert.Equal("Ali Veli", c!.FirstName);
        Assert.Equal("Yılmaz", c.LastName);
        Assert.Null(c.TaxNumber);
        Assert.Equal("10000000146", c.TcNumber);
    }

    [Fact]
    public void Cari_Plan_ReferansKartlaAyni()
    {
        var (c, _) = CardValidator.Customer(Firma(r => r.EInvoice = "e-Fatura"));
        var plan = CardPlanBuilder.Customer(new CardPlanBuilder.CustomerInput(c!, 1, Settings, CariCounter, Now, "ENTEGRASYON"));
        Assert.Equal(new[] { ("CARI_GEN", "CARI#1"), ("SAYAC_CR_1_GEN", "SAYAC") }, plan.Generators);
        var row = Assert.Single(plan.Rows);
        Assert.Equal("CARI", row.Table);
        var code = Assert.IsType<DerivedValue>(row.Columns["CARIKODU"]);
        Assert.Equal("PBE1625", code.Compute(1625));
        Assert.Equal(Now.Date, Lit(row, "KAYIT_TARIHI"));
        Assert.Equal(1, Lit(row, "EFATURA_KULLAN"));
        Assert.Equal(2, Lit(row, "EFATURA_SENARYO"));   // e-Fatura → TİCARİ (7196)
        Assert.Equal("$", Lit(row, "DOVIZ_BIRIMI"));
        Assert.Equal("120", Lit(row, "MUHKODU_ALIS"));
        Assert.Equal("TÜRKİYE", Lit(row, "ULKESI_1"));
        Assert.Equal("0", Lit(row, "KAREKOD_TRSALAN"));
        Assert.False(row.Columns.ContainsKey("WEB_USER_PASSW"));   // bilinçli fark

        var earsiv = CardPlanBuilder.Customer(new CardPlanBuilder.CustomerInput(c!, 2, Settings, CariCounter, Now, "ENTEGRASYON")).Rows[0];
        Assert.Equal(2, Lit(earsiv, "EFATURA_KULLAN"));
        Assert.Equal(1, Lit(earsiv, "EFATURA_SENARYO"));     // e-Arşiv → TEMEL (7195)
    }

    [Fact]
    public void Stok_FiyatsizKart_TekSatir()
    {
        var (s, errors) = CardValidator.Stock(new StockCardRequest { Name = "TEST-STOK", VatRate = 20m }, Vat);
        Assert.Empty(errors);
        var plan = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(s!, Settings, StokCounter, Now, "uzak"));
        var row = Assert.Single(plan.Rows);   // 12007: fiyat girilmeyen kartta STOK_FIYAT yok
        Assert.Equal("ST06043", Assert.IsType<DerivedValue>(row.Columns["STOKKODU"]).Compute(6043));
        Assert.Equal("V01", Lit(row, "BIRIMLER"));
        Assert.Equal(20m, Lit(row, "KDV_ORANI"));
        Assert.Equal(20m, Lit(row, "KDV_ORANI_ALIS"));
        Assert.Equal("PRODOSMAGAZA", Lit(row, "DEPO_ADI"));
        Assert.Equal(-1, Lit(row, "ENTRYKDVDEPARTMAN"));
        Assert.Null(Lit(row, "BARKODU"));
    }

    /// <summary>AYAR.STOK_BAKIYE_UYARI: 001'de 0 → STOK.BAKIYE_UYARI plana girmez; 007'de 1 → 1 yazılır (referans stok 10189, 007 kartlarının 1410'u).</summary>
    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public void Stok_BakiyeUyari_SirketAyarindan(int balanceWarning, bool expect)
    {
        var (s, _) = CardValidator.Stock(new StockCardRequest { Name = "X", VatRate = 20m }, Vat);
        var plan = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(s!, Settings with { BalanceWarning = balanceWarning }, StokCounter, Now, "uzak"));
        var row = Assert.Single(plan.Rows);
        Assert.Equal(expect, row.Columns.ContainsKey("BAKIYE_UYARI"));
        if (expect) Assert.Equal(1, Lit(row, "BAKIYE_UYARI"));
    }

    [Fact]
    public void Stok_DolarFiyat_SekizSatir_Satis1()
    {
        var (s, errors) = CardValidator.Stock(new StockCardRequest { Name = "Toner", Barcode = "8681830033141", Price = 19m, PriceCurrency = "USD", VatRate = 20m }, Vat);
        Assert.Empty(errors);
        var plan = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(s!, Settings, StokCounter, Now, "ENTEGRASYON"));
        var prices = plan.RowsOf("STOK_FIYAT").ToList();
        Assert.Equal(8, prices.Count);   // 4 alış + 4 satış (12006, 11841)
        Assert.Equal(new[] { "ALIŞ FİYATI -1", "ALIŞ FİYATI -2", "ALIŞ FİYATI -3", "ALIŞ FİYATI -4",
                             "SATIŞ FİYATI -1", "SATIŞ FİYATI -2", "SATIŞ FİYATI -3", "SATIŞ FİYATI -4" },
            prices.Select(p => (string)Lit(p, "TANIMI")!));
        Assert.All(prices, p => { Assert.Equal("$", Lit(p, "HESAP")); Assert.Equal(2, Lit(p, "KPB_MI")); });
        var sale = prices[4];
        Assert.Equal(19m, Lit(sale, "FIYATI"));
        Assert.Equal(1, Lit(sale, "SF_ETIKET_BASILACAK"));   // WOLVOX'ta STOK_FIYATUPDATE trigger'ı (11841)
        Assert.All(prices.Where(p => p != sale), p => Assert.Equal(0m, Lit(p, "FIYATI")));
        Assert.All(prices, p => Assert.Equal(new GeneratorValue("STOK_GEN", "STOK#1"), p.Columns["BLSTKODU"]));
        Assert.Equal(1 + 1 + 8, plan.Generators.Count);   // STOK_GEN, sayaç, 8 × STOK_FIYAT_GEN
        Assert.False(prices[0].Columns.ContainsKey("FIYAT_DEG_TARIHI"));   // STOK_FIYAT_INSERT trigger'ı doldurur
    }

    [Fact]
    public void Stok_TlFiyat_KdvDahil_HaricCevrilir()
    {
        var (s, errors) = CardValidator.Stock(new StockCardRequest { Name = "Kağıt", Price = 150m, PriceCurrency = "TRY", PriceIncludesVat = true, VatRate = 20m }, Vat);
        Assert.Empty(errors);
        Assert.Equal(125m, s!.PriceExclVat);
        var (u, _) = CardValidator.Stock(new StockCardRequest { Name = "Kağıt", Price = 100m, PriceCurrency = "USD", PriceIncludesVat = true, VatRate = 20m }, Vat);
        Assert.Equal(83.333m, u!.PriceExclVat);   // dolar 3 hane
        var plan = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(s, Settings, StokCounter, Now, "ENTEGRASYON"));
        Assert.All(plan.RowsOf("STOK_FIYAT"), p => { Assert.Equal("TL", Lit(p, "HESAP")); Assert.Equal(1, Lit(p, "KPB_MI")); });
    }

    [Theory]
    [InlineData(18, "KDV oranı")]
    [InlineData(20, "en fazla 3 ondalık", 1.2345, "USD")]
    [InlineData(20, "negatif", -1)]
    public void Stok_GecersizAlanlar(int vat, string expected, double price = 1, string cur = "TRY")
    {
        var (s, errors) = CardValidator.Stock(new StockCardRequest { Name = "X", Price = (decimal)price, PriceCurrency = cur, VatRate = vat }, Vat);
        Assert.Null(s);
        Assert.Contains(errors, e => e.Contains(expected));
    }

    [Fact]
    public void Stok_BarkoddaBoslukOlmaz()
    {
        var (s, errors) = CardValidator.Stock(new StockCardRequest { Name = "X", Barcode = "868 1830", VatRate = 20m }, Vat);
        Assert.Null(s);
        Assert.Contains(errors, e => e.Contains("Barkod"));
    }

    [Fact]
    public void Profil_KartTablolarinaSifirYazar_TriggerKolonunaDokunmaz()
    {
        var (s, _) = CardValidator.Stock(new StockCardRequest { Name = "X", Price = 5m, VatRate = 20m }, Vat);
        var plan = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(s!, Settings, StokCounter, Now, "ENTEGRASYON"));
        var profile = new DefaultValueProfile();
        profile.Tables["STOK"] = new() { ["SILINDI_YOK"] = "0", ["ANA_STOK"] = "0" };
        profile.Tables["STOK_FIYAT"] = new() { ["FIYAT_DEG_TARIHI"] = "0", ["KAR_MARJI"] = "0" };
        profile.Apply(plan);
        Assert.Equal(0, Lit(plan.Rows[0], "ANA_STOK"));
        Assert.All(plan.RowsOf("STOK_FIYAT"), p => Assert.False(p.Columns.ContainsKey("FIYAT_DEG_TARIHI")));
        Assert.All(plan.RowsOf("STOK_FIYAT"), p => Assert.Equal(0, Lit(p, "KAR_MARJI")));
    }

    [Theory]
    [InlineData("0262 333 33 33", "2623333333")]
    [InlineData("+90 532 123 45 67", "5321234567")]
    [InlineData("00905321234567", "5321234567")]
    [InlineData("", null)]
    public void Telefon(string raw, string? expected) => Assert.Equal(expected, CardValidator.Phone(raw));
}

public class TcmbRatesTests
{
    [Fact]
    public void TodayXml_UsdDovizAlisSatis()
    {
        const string xml = """
            <?xml version="1.0" encoding="UTF-8"?>
            <Tarih_Date Tarih="06.10.2026" Date="10/06/2026" Bulten_No="2026/188">
              <Currency CrossOrder="0" Kod="USD" CurrencyCode="USD"><Unit>1</Unit><ForexBuying>49.0918</ForexBuying><ForexSelling>49.1802</ForexSelling><BanknoteSelling>49.2540</BanknoteSelling></Currency>
              <Currency CrossOrder="10" Kod="JPY" CurrencyCode="JPY"><Unit>100</Unit><ForexBuying>32.9</ForexBuying><ForexSelling>33.1</ForexSelling></Currency>
            </Tarih_Date>
            """;
        var usd = Wolvox.Invoice.Api.Web.TcmbRates.Parse(xml, "USD")!;
        Assert.Equal(49.0918m, usd.ForexBuying);
        Assert.Equal(49.1802m, usd.ForexSelling);   // döviz satış (efektif değil)
        Assert.Equal(new DateOnly(2026, 10, 6), usd.Date);
        Assert.Equal(0.331m, Wolvox.Invoice.Api.Web.TcmbRates.Parse(xml, "JPY")!.ForexSelling);   // 100 birim
        Assert.Null(Wolvox.Invoice.Api.Web.TcmbRates.Parse(xml, "EUR"));
    }
}

public class IsbankRatesTests
{
    // isbank.com.tr/doviz-kurlari tablosu (2026-10-07): Döviz Cinsi | Banka Alış | Banka Satış
    private const string Html = """
        <table class="dk_MT"><tr class="dk_HdrTr"><td>Döviz Cinsi</td><td>Banka Alış</td><td>Banka Satış</td></tr>
        <tr id="ctl00_ctl19_g_x_ctl00_FxRatesRepeater_ctl00_fxItem" class="dk_L0">
          <td>
            <img id="ctl00_FxRatesRepeater_ctl00_countryImage" src="https://gorsel.isbank.com.tr/sttk/StaticFiles/Isbank/images/icons/USD.png" />
            USD
            <span> Amerikan Doları </span>
          </td>
          <td>
            47,8903
          </td>
          <td>
            50,5406
          </td>
        </tr>
        <tr id="ctl00_FxRatesRepeater_ctl01_fxItem" class="dk_L1"><td><img src="https://x/icons/EUR.png" /> EUR <span>Avro</span></td><td>53,8958</td><td>56,9087</td></tr>
        </table>
        """;

    [Fact]
    public void UsdBankaAlisSatis() =>
        Assert.Equal((47.8903m, 50.5406m), Wolvox.Invoice.Api.Web.IsbankRates.ParseUsd(Html));

    [Theory]
    [InlineData("<td>yok</td>")]
    [InlineData("""<img src="/icons/USD.png" /> USD </td><td>50,5406</td><td>47,8903</td>""")]   // alış > satış: yanlış hücre
    public void SayfaDegisirseNull(string html) => Assert.Null(Wolvox.Invoice.Api.Web.IsbankRates.ParseUsd(html));
}
