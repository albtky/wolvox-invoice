using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Validation;
using static Wolvox.Invoice.Tests.TestData;

namespace Wolvox.Invoice.Tests;

public class ValidationTests
{
    private static readonly DateOnly Today = new(2026, 9, 29);
    private readonly InvoiceValidator _v = new(new IntegrationOptions(), () => Today);

    private IEnumerable<string> Fields(InvoiceRequest r) => _v.Validate(r).Select(i => i.Field);

    [Fact]
    public void GecerliIstek_HataYok() => Assert.Empty(_v.Validate(Request()));

    [Theory]
    [InlineData("MASAÜSTÜ BİLGİSAYAR", true)]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("a\nb", false)]                       // satır sonu: e-belge/XML için yasak
    public void SatirAdi_KuralDisiReddedilir(string? name, bool ok)
    {
        var r = Request();
        r.Items[0].Description = name;
        Assert.Equal(ok, !Fields(r).Any(f => f.EndsWith(".description")));
    }

    [Fact]
    public void SatirAdi_250KarakterdenUzunReddedilir()
    {
        var r = Request();
        r.Items[0].Description = new string('A', InvoiceItem.DescriptionMaxLength + 1);
        Assert.Contains("items[0].description", Fields(r));
        r.Items[0].Description = new string('A', InvoiceItem.DescriptionMaxLength);
        Assert.DoesNotContain("items[0].description", Fields(r));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ORDER 123")]      // boşluk
    [InlineData("ORDER/123")]      // izin verilmeyen karakter
    public void GecersizExternalId(string id) => Assert.Contains("external_id", Fields(Request(id)));

    [Fact]
    public void CokUzunExternalId() => Assert.Contains("external_id", Fields(Request(new string('A', 65))));

    [Fact]
    public void CariTanimlayicisiYoksa_IsimleEslestirmeYapilmaz()
    {
        var r = Request();
        r.Customer = new CustomerInfo { Name = "TEST CARI" };
        Assert.Contains("customer", Fields(r));
    }

    [Fact]
    public void GecersizVkn() { var r = Request(); r.Customer.TaxNumber = "1234567891"; Assert.Contains("customer.tax_number", Fields(r)); }

    [Fact]
    public void GecersizTckn() { var r = Request(); r.Customer.TcNumber = "10000000147"; Assert.Contains("customer.tc_number", Fields(r)); }

    [Theory]
    [InlineData(18)]
    [InlineData(8)]
    [InlineData(-1)]
    public void DesteklenmeyenKdvOrani(decimal vat) => Assert.Contains("items[0].vat_rate", Fields(Request(items: Item(vat: vat))));

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(10)]
    [InlineData(20)]
    public void DesteklenenKdvOranlari(decimal vat) => Assert.Empty(_v.Validate(Request(items: Item(vat: vat))));

    [Fact]
    public void SifirMiktar() => Assert.Contains("items[0].quantity", Fields(Request(items: Item(qty: 0))));

    [Fact]
    public void NegatifFiyat() => Assert.Contains("items[0].unit_price", Fields(Request(items: Item(price: -1))));

    [Fact]
    public void IskontoAralikDisi() => Assert.Contains("items[0].discount_rate", Fields(Request(items: Item(disc: 101))));

    [Fact]
    public void StokKoduBos() => Assert.Contains("items[0].stock_code", Fields(Request(items: Item(code: ""))));

    [Fact]
    public void SatirYok() { var r = Request(); r.Items.Clear(); Assert.Contains("items", Fields(r)); }

    [Fact]
    public void DovizDesteklenmiyor() { var r = Request(); r.Invoice.Currency = "USD"; Assert.Contains("invoice.currency", Fields(r)); }

    [Fact]
    public void IleriTarih() { var r = Request(); r.Invoice.InvoiceDate = Today.AddDays(1); Assert.Contains("invoice.invoice_date", Fields(r)); }

    [Fact]
    public void BugununTarihiKabul() { var r = Request(); r.Invoice.InvoiceDate = Today; Assert.Empty(_v.Validate(r)); }

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    public void YediGuneKadarGeriyeTarihKabul(int days) { var r = Request(); r.Invoice.InvoiceDate = Today.AddDays(-days); Assert.Empty(_v.Validate(r)); }

    private static InternetSaleInfo Web() => new()
    {
        WebAddress = "https://www.prodos.com.tr", PaymentMethod = "KREDIKARTI/BANKAKARTI",
        PaymentDate = Today, ShipmentDate = Today, Carrier = new CarrierInfo { TaxNumber = "9990000013", Name = "TEST KARGO A.S." },
    };

    [Fact]
    public void AlistanIade_ReferansZorunlu()
    {
        var r = Request(); r.Invoice.Type = "PURCHASE_RETURN";
        Assert.Contains("invoice.return_of", Fields(r));
        r.Invoice.ReturnOf = new ReturnReference { InvoiceNo = "YZA2026000000001", InvoiceDate = Today.AddDays(-4) };
        Assert.Empty(_v.Validate(r));
        r.Invoice.ReturnOf.InvoiceDate = Today.AddDays(1);
        Assert.Contains("invoice.return_of.invoice_date", Fields(r));
    }

    [Fact]
    public void SatistaIadeReferansiKabulEdilmez()
    {
        var r = Request(); r.Invoice.ReturnOf = new ReturnReference { InvoiceNo = "X", InvoiceDate = Today };
        Assert.Contains("invoice.return_of", Fields(r));
    }

    [Fact]
    public void InternetSatisi_GecerliKabul() { var r = Request(); r.Invoice.InternetSale = Web(); Assert.Empty(_v.Validate(r)); }

    [Fact]
    public void InternetSatisi_ZorunluAlanlar()
    {
        var r = Request();
        r.Invoice.InternetSale = new InternetSaleInfo { WebAddress = "prodos", PaymentMethod = "NAKIT" };
        var f = Fields(r).ToList();
        Assert.Contains("invoice.internet_sale.web_address", f);
        Assert.Contains("invoice.internet_sale.payment_method", f);
        Assert.Contains("invoice.internet_sale.payment_date", f);
        Assert.Contains("invoice.internet_sale.shipment_date", f);
        Assert.Contains("invoice.internet_sale.carrier", f);
    }

    [Fact]
    public void InternetSatisi_OdemeAracisiAdiZorunlu()
    {
        var r = Request(); var w = Web(); w.PaymentMethod = "ODEMEARACISI"; r.Invoice.InternetSale = w;
        Assert.Contains("invoice.internet_sale.payment_intermediary", Fields(r));
    }

    [Fact]
    public void YediGundenEskiTarihReddedilir() { var r = Request(); r.Invoice.InvoiceDate = Today.AddDays(-8); Assert.Contains("invoice.invoice_date", Fields(r)); }

    [Fact]
    public void FaturaIskontosuKabulEdilir() { var r = Request(); r.Invoice.DiscountRate = 10; Assert.Empty(_v.Validate(r)); }

    [Fact]
    public void FaturaVeSatirIskontosuBirlikteReddedilir()
    {
        var r = Request(items: Item(disc: 5));
        r.Invoice.DiscountRate = 10;
        Assert.Contains("invoice.discount_rate", Fields(r));
    }

    [Theory]
    [InlineData("TEMEL", true)]
    [InlineData("TICARI", true)]
    [InlineData("KAMU", false)]
    public void Senaryo(string s, bool ok) { var r = Request(); r.Invoice.Scenario = s; Assert.Equal(ok, !Fields(r).Contains("invoice.scenario")); }

    [Fact]
    public void HarcamaBirimiVergiNoDogrulanir()
    {
        var r = Request();
        r.Invoice.DocumentCurrency = "EUR";
        Assert.Contains("invoice.document_currency", Fields(r));
        r.Invoice.DocumentCurrency = "USD"; r.Invoice.CurrencyTracking = false;
        Assert.Contains("invoice.document_currency", Fields(r));
        r.Invoice.DocumentCurrency = null; r.Invoice.CurrencyTracking = null;
        r.Invoice.ExchangeRate = 48.12345m;
        Assert.Contains("invoice.exchange_rate", Fields(r));
        r.Invoice.ExchangeRate = 48.878m;
        Assert.DoesNotContain("invoice.exchange_rate", Fields(r));
        r.Invoice.ExchangeRate = null;
        r.Invoice.SpendingUnitTaxNumber = "123";
        Assert.Contains("invoice.spending_unit_tax_number", Fields(r));
        r.Invoice.SpendingUnitTaxNumber = TestData.ValidVkn;
        Assert.Empty(_v.Validate(r));
    }

    [Fact]
    public void SadeceSatisDesteklenir() { var r = Request(); r.Invoice.Type = "RETURN"; Assert.Contains("invoice.type", Fields(r)); }
}

public class TaxIdValidatorTests
{
    [Theory]
    [InlineData(TestData.ValidTckn, true)]
    [InlineData("10000000147", false)] // son hane
    [InlineData("10000000136", false)] // 10. hane
    [InlineData("00000000146", false)] // 0 ile başlayamaz
    [InlineData("1000000014", false)]  // 10 hane
    [InlineData("1000000014A", false)]
    [InlineData(null, false)]
    public void Tckn(string? value, bool valid) => Assert.Equal(valid, TaxIdValidator.IsValidTckn(value));

    [Theory]
    [InlineData(TestData.ValidVkn, true)]
    [InlineData("1234567891", false)]
    [InlineData("123456789", false)]
    [InlineData("12345678901", false)]
    [InlineData("12345678A0", false)]
    [InlineData(null, false)]
    public void Vkn(string? value, bool valid) => Assert.Equal(valid, TaxIdValidator.IsValidVkn(value));
}
