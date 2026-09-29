using Wolvox.Invoice.Core.Invoice;
using static Wolvox.Invoice.Tests.TestData;

namespace Wolvox.Invoice.Tests;

/// <summary>Beklenen değerler WOLVOX'ta manuel kesilen test faturalarından (docs/wolvox-invoice-write-model.md).</summary>
public class InvoiceCalculatorTests
{
    [Fact]
    public void Senaryo1_TekSatir_Kdv20()
    {
        var c = InvoiceCalculator.Calculate(Request(items: Item(price: 100, vat: 20)));
        Assert.Equal(100m, c.Subtotal);
        Assert.Equal(0m, c.DiscountTotal);
        Assert.Equal(100m, c.NetTotal);
        Assert.Equal(20m, c.VatTotal);
        Assert.Equal(120m, c.GrandTotal);
        Assert.Equal(new VatGroup(20m, 100m, 20m), Assert.Single(c.VatGroups));
    }

    [Fact]
    public void Senaryo2_SatirIskontosu_Yuzde1()
    {
        var c = InvoiceCalculator.Calculate(Request(items: Item(price: 100, vat: 20, disc: 1)));
        var line = Assert.Single(c.Lines);
        Assert.Equal(1m, line.LineDiscount);    // FATURAHR.ISK_TUTAR_STOK
        Assert.Equal(99m, line.Net);            // ISK_SNTUTAR_STOK / KPB_TOPLAM_TUTAR
        Assert.Equal(118.80m, line.Total);      // KPB_KDVLI_TUTAR
        Assert.Equal(100m, c.Subtotal);         // TOPLAM_ALT_KPB
        Assert.Equal(1m, c.DiscountTotal);      // TOPLAM_ISK_KPB
        Assert.Equal(99m, c.NetTotal);          // TOPLAM_ARA_KPB
        Assert.Equal(19.80m, c.VatTotal);       // TOPLAM_KDV_KPB
        Assert.Equal(118.80m, c.GrandTotal);    // TOPLAM_GENEL_KPB
    }

    /// <summary>Hesaplayıcı fatura altı iskontoyu KDV öncesi satırlara dağıtabiliyor; ancak WOLVOX yazımı doğrulanmadığı için doğrulayıcı reddediyor.</summary>
    [Fact]
    public void FaturaAltiIskonto_Yuzde10_SatiraDagitilir()
    {
        var req = Request(items: Item(price: 100, vat: 20));
        req.Invoice.DiscountRate = 10;
        var c = InvoiceCalculator.Calculate(req);
        var line = Assert.Single(c.Lines);
        Assert.Equal(10m, line.InvoiceDiscount); // FATURAHR.ISK_TUTAR_1
        Assert.Equal(90m, line.Net);             // ISK_SNTUTAR_1
        Assert.Equal(10m, c.DiscountTotal);
        Assert.Equal(90m, c.NetTotal);
        Assert.Equal(18m, c.VatTotal);
        Assert.Equal(108m, c.GrandTotal);
    }

    [Fact]
    public void Senaryo5_CokSatir_Kdv1_10_20()
    {
        var c = InvoiceCalculator.Calculate(Request(items: new[] { Item(vat: 1), Item(vat: 10), Item(vat: 20) }));
        Assert.Equal(300m, c.Subtotal);
        Assert.Equal(31m, c.VatTotal);
        Assert.Equal(331m, c.GrandTotal);
        Assert.Equal(new[]
        {
            new VatGroup(1m, 100m, 1m),
            new VatGroup(10m, 100m, 10m),
            new VatGroup(20m, 100m, 20m),
        }, c.VatGroups);
        Assert.Equal(new[] { 1, 2, 3 }, c.Lines.Select(l => l.LineNo));
    }

    [Fact]
    public void KdvsizSatir()
    {
        var c = InvoiceCalculator.Calculate(Request(items: Item(price: 250, vat: 0)));
        Assert.Equal(0m, c.VatTotal);
        Assert.Equal(250m, c.GrandTotal);
        Assert.Equal(new VatGroup(0m, 250m, 0m), Assert.Single(c.VatGroups));
    }

    [Fact]
    public void AyniOranliSatirlarTekKdvGrubundaToplanir()
    {
        var c = InvoiceCalculator.Calculate(Request(items: new[] { Item(price: 10, vat: 20), Item(price: 15.5m, vat: 20) }));
        Assert.Equal(new VatGroup(20m, 25.5m, 5.1m), Assert.Single(c.VatGroups));
    }

    [Fact]
    public void Referans16029_KurusluTutarlar_WolvoxHassasiyeti()
    {
        // WOLVOX 16029: satır tutarları yuvarlanmaz, KDV oran bazında ve genel toplam 4 haneye yuvarlanır.
        var c = InvoiceCalculator.Calculate(Request(items: new[]
        {
            Item(qty: 3, price: 33.335m, vat: 10, disc: 5),
            Item(qty: 2.5m, price: 12.40m, vat: 20),
        }));
        Assert.Equal(100.005m, c.Lines[0].Gross);          // KPB_ARA_TUTAR
        Assert.Equal(5.00025m, c.Lines[0].LineDiscount);   // ISK_TUTAR_1
        Assert.Equal(95.00475m, c.Lines[0].Net);           // KPB_TOPLAM_TUTAR
        Assert.Equal(104.505225m, c.Lines[0].Total);       // KPB_KDVLI_TUTAR
        Assert.Equal(131.005m, c.Subtotal);                // TOPLAM_ALT_KPB
        Assert.Equal(5.00025m, c.DiscountTotal);           // TOPLAM_ISK_KPB
        Assert.Equal(126.00475m, c.NetTotal);              // TOPLAM_ARA_KPB
        Assert.Equal(new[] { new VatGroup(10m, 95.00475m, 9.5005m), new VatGroup(20m, 31m, 6.2m) }, c.VatGroups);
        Assert.Equal(15.7005m, c.VatTotal);                // TOPLAM_KDV_KPB
        Assert.Equal(141.7053m, c.GrandTotal);             // TOPLAM_GENEL_KPB
    }

    [Fact]
    public void KaynakToplamiKurusDuzeyindeKarsilastirilir()
    {
        var c = InvoiceCalculator.Calculate(Request(items: new[]
        {
            Item(qty: 3, price: 33.335m, vat: 10, disc: 5),
            Item(qty: 2.5m, price: 12.40m, vat: 20),
        }));
        Assert.Empty(InvoiceCalculator.CompareTotals(c, new SourceTotals { GrandTotal = 141.71m }));
        Assert.Single(InvoiceCalculator.CompareTotals(c, new SourceTotals { GrandTotal = 141.70m }));
    }

    [Fact]
    public void OndalikMiktar()
    {
        var c = InvoiceCalculator.Calculate(Request(items: Item(qty: 2.5m, price: 12.40m, vat: 1)));
        Assert.Equal(31.00m, c.Subtotal);
        Assert.Equal(0.31m, c.VatTotal);
        Assert.Equal(31.31m, c.GrandTotal);
    }

    [Fact]
    public void KaynakToplamiEslesirse_FarkYok()
    {
        var c = InvoiceCalculator.Calculate(Request());
        Assert.Empty(InvoiceCalculator.CompareTotals(c, new SourceTotals { GrandTotal = 120m, VatTotal = 20m, Subtotal = 100m }));
        Assert.Empty(InvoiceCalculator.CompareTotals(c, null));
    }

    [Fact]
    public void KaynakToplamiFarkliysa_FarkRaporlanir()
    {
        var c = InvoiceCalculator.Calculate(Request());
        var diffs = InvoiceCalculator.CompareTotals(c, new SourceTotals { GrandTotal = 120.01m, VatTotal = 20m });
        var d = Assert.Single(diffs);
        Assert.StartsWith("grand_total", d);
    }
}
