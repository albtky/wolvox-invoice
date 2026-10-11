using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Alış faturası (gelen e-faturadan) planı. Tutarlar 001'deki WOLVOX alış faturası 15513'ten (2 satır, fiyat TL'den, cari $):
/// compare-golden 15513 210/210, 15660 (fiyat $'dan) 146/146. Kimlik/ad alanları sentetik.
/// </summary>
public class PurchasePlanTests
{
    private static readonly DateTime At = new(2026, 5, 19, 16, 51, 42, 280);
    private static readonly WolvoxSettings Settings = new(20m, "PRODOSMAGAZA", true, true, 1, true, 10, 4, 4,
        Purchase: new PurchaseSettings(20m, true, 10, 0, true));
    private static readonly InvoiceCounter AfCounter = new(25, "AF", 5, "AF", null, null);
    private static readonly ExchangeRate Usd = new("$", 45.4477m, 45.5296m, new DateTime(2026, 5, 19, 9, 27, 0));

    private static readonly CustomerDetails Supplier = new(
        4532, "PBE0001", "TEDARİKÇİ A.Ş.", null, null, "1234567890", null, "VD", null, "ADRES", "KOCAELİ", "İZMİT", "TÜRKİYE", null,
        true, "$", 1, 1, 2, 1, 1);

    private static readonly Dictionary<string, StockDetails> Stocks = new()
    {
        ["ST05902"] = new(11848, "ST05902", "MÜREKKEP  SİYAH 664 ORİJİNAL", "ADET", "PRODOSMAGAZA", true, "$", "V01"),
        ["ST05903"] = new(11849, "ST05903", "MÜREKKEP  RENKLİ", "ADET", "PRODOSMAGAZA", true, "$", "V01"),
    };

    private static InvoiceRequest Purchase(decimal? fx1 = null, decimal? fx2 = null, decimal p1 = 450.96084m, decimal p2 = 261.9217m) => new()
    {
        ExternalId = "IN-TEST",
        Customer = new CustomerInfo { Code = "PBE0001" },
        Invoice = new InvoiceHeader { Type = "PURCHASE", Currency = "TRY", SupplierInvoiceNo = "ABC2026000000123" },
        Items = new()
        {
            new InvoiceItem { StockCode = "ST05902", Quantity = 10, UnitPrice = p1, VatRate = 20, Unit = "ADET", UnitPriceFx = fx1 },
            new InvoiceItem { StockCode = "ST05903", Quantity = 10, UnitPrice = p2, VatRate = 20, Unit = "ADET", UnitPriceFx = fx2 },
        },
    };

    private static WritePlan Build(InvoiceRequest req, ExchangeRate? rate = null) =>
        InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(req, InvoiceCalculator.Calculate(req), Supplier, Stocks, Settings, AfCounter,
            rate ?? Usd, At, "aliakyuz"));

    private static object? Lit(PlanRow row, string col) => row.Columns.TryGetValue(col, out var v) ? Assert.IsType<Literal>(v).Value : null;

    [Fact]
    public void Baslik_TurNumaraSayac_DovizKdvToplamSonraYuvarlanir()
    {
        var plan = Build(Purchase());
        Assert.DoesNotContain(plan.Generators, g => g.Generator.StartsWith("SAYAC_"));   // AF sayacı tüketilmez
        var f = plan.RowsOf("FATURA").Single();
        Assert.Equal(5, Lit(f, "FATURA_DURUMU"));
        Assert.Equal("ABC2026000000123", Lit(f, "FATURA_NO"));
        Assert.Equal(25L, Lit(f, "BLSAYACKODU"));
        Assert.Equal("IADE", Lit(f, "EFATURA_TIPI"));
        Assert.Null(Lit(f, "EFATURA_SENARYO"));
        Assert.Equal(7128.8254m, Lit(f, "TOPLAM_ARA_KPB"));
        Assert.Equal(1425.7651m, Lit(f, "TOPLAM_KDV_KPB"));
        Assert.Equal(8554.5905m, Lit(f, "TOPLAM_GENEL_KPB"));
        Assert.Equal(31.3151m, Lit(f, "TOPLAM_KDV_DVZ"));     // satışta Σ round4 = 31,3152 olurdu
        Assert.Equal(187.8907m, Lit(f, "TOPLAM_GENEL_DVZ"));
        // AF_OTO_ACIKLAMA_BSL: her stok adının ilk 10 karakteri
        Assert.Equal("MÜREKKEP  ,MÜREKKEP  ", Lit(f, "ACIKLAMA"));
    }

    [Fact]
    public void StokGirisi_CariAlacak()
    {
        var plan = Build(Purchase());
        var sh = plan.RowsOf("STOKHR").First();
        Assert.Equal(10m, Lit(sh, "KPB_GMIK"));
        Assert.Equal(4509.6084m, Lit(sh, "KPB_GTUT"));
        Assert.Equal(1, Lit(sh, "TUTAR_TURU"));
        Assert.False(sh.Columns.ContainsKey("KPB_CMIK"));
        Assert.Equal("ABC2026000000123", Lit(sh, "EVRAK_NO"));
        var ch = plan.RowsOf("CARIHR").Single();
        Assert.Equal(8554.5905m, Lit(ch, "KPB_ATUT"));
        Assert.Equal(187.8907m, Lit(ch, "DVZ_ATUT"));
        Assert.Equal(1, Lit(ch, "MUH_DURUM"));
        Assert.Null(Lit(ch, "KPBDVZ"));
        Assert.False(ch.Columns.ContainsKey("KPB_BTUT"));
    }

    [Fact]
    public void DovizdenGirilenFiyat_KpbdvzYazilmaz_DovizFiyatiTam()
    {
        // 15660: 8 × 69 $ × 45,2714 = 24989,8128 TL; fiyat dövizden girildi → KPBDVZ 0 (yazılmaz)
        var rate = new ExchangeRate("$", 45.19m, 45.2714m, At);
        var req = Purchase(fx1: 69m, fx2: 10m, p1: 69m * 45.2714m, p2: 10m * 45.2714m);
        req.Items[0].Quantity = 8;
        var hr = Build(req, rate).RowsOf("FATURAHR").First();
        Assert.Null(Lit(hr, "KPBDVZ"));
        Assert.Equal(3123.7266m, Lit(hr, "KPB_FIYATI"));
        Assert.Equal(69m, Lit(hr, "DVZ_FIYATI"));
        Assert.Equal(552m, Lit(hr, "DVZ_ARA_TUTAR"));
    }
}
