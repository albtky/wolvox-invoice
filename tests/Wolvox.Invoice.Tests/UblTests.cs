using System.Xml.Linq;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>Beklenen değerler WOLVOX'un EDM'ye gönderdiği referans UBL'lerden (docs/edm-integration.md).</summary>
public class UblTests
{
    [Theory]
    [InlineData(120, "Yüzyirmi . ₺")]
    [InlineData(108, "Yüzsekiz . ₺")]
    [InlineData(1100, "BinYüz . ₺")]
    [InlineData(2448, "İkibinDörtyüzkırksekiz . ₺")]
    [InlineData(2750, "İkibinYediyüzelli . ₺")]
    [InlineData(7150, "YedibinYüzelli . ₺")]
    [InlineData(10512, "OnbinBeşyüzoniki . ₺")]
    [InlineData(118.80, "Yüzonsekiz . ₺ Seksen . Kr")]
    public void TutarYaziyla_WolvoxBicimi(decimal amount, string expected) =>
        Assert.Equal(expected, TurkishAmountInWords.Format(amount));

    [Fact]
    public void BirimKodlari()
    {
        Assert.Equal("C62", UnitCodes.For("ADET"));
        Assert.Equal("KGM", UnitCodes.For("kg"));
        Assert.Throws<InvalidOperationException>(() => UnitCodes.For("BILINMEYEN"));
    }

    [Theory]
    [InlineData("100", 100)]
    [InlineData("19.8", 19.8)]
    [InlineData("916.67", 916.67)]
    [InlineData("0.1", 0.1)]
    public void SayiBicimi(string expected, decimal v) => Assert.Equal(expected, UblWriter.Num(v));

    private static UblParty Party(string scheme, string id, string? partyName, string? first) => new(
        scheme, id, partyName, first, first is null ? null : ".",
        new UblAddress("İZMİT", "İZMİT", "KOCAELİ", "TÜRKİYE"), "TEPECİK", "2623333333", "test@test.com", AddressHasIdElement: true);

    /// <summary>PBS2026000000125 yapısı: %1 tutar iskontosu, satır AllowanceCharge, toplamda AllowanceTotalAmount.</summary>
    [Fact]
    public void Iskontolu_EArsiv_YapisiReferanslaAyni()
    {
        var inv = new UblInvoice(UblProfile.EArsivFatura, "PBS2026000000125", Guid.Parse("93A18F09-E930-4A59-8B3B-500F62C3B009"),
            new DateTime(2026, 9, 29, 5, 6, 4), new[] { "E_MAIL:test@test.com" }, "KAGIT", "PBA000002634", null,
            Party("TCKN", "11111111111", null, "SATICI"), Party("TCKN", "11111111111", null, "TEST_CARI"),
            new[] { new UblTaxSubtotal(20, 99, 19.8m) }, 100, 99, 118.8m, 1, 118.8m,
            new[] { new UblLine(1, 1, "C62", 99, new UblAllowance(null, 1, 100), 20, 19.8m, "TEST-STOK", "ST06042", 100, "(Memo)|||") });
        var x = UblWriter.Write(inv);
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;

        Assert.Equal("EARSIVFATURA", x.Root!.Element(cbc + "ProfileID")!.Value);
        var refs = x.Root.Elements(cac + "AdditionalDocumentReference").ToList();
        Assert.Equal("SendingType", refs[0].Element(cbc + "DocumentTypeCode")!.Value);
        Assert.Equal("PBA000002634", refs[1].Element(cbc + "DocumentType")!.Value);

        var total = x.Root.Element(cac + "LegalMonetaryTotal")!.Elements().Select(e => $"{e.Name.LocalName}={e.Value}").ToList();
        Assert.Equal(new[] { "LineExtensionAmount=100", "TaxExclusiveAmount=99", "TaxInclusiveAmount=118.8", "AllowanceTotalAmount=1", "PayableAmount=118.8" }, total);

        var line = x.Root.Element(cac + "InvoiceLine")!;
        Assert.Equal(new[] { "ID", "Note", "InvoicedQuantity", "LineExtensionAmount", "AllowanceCharge", "TaxTotal", "Item", "Price" },
            line.Elements().Select(e => e.Name.LocalName));
        var ac = line.Element(cac + "AllowanceCharge")!;
        Assert.Null(ac.Element(cbc + "MultiplierFactorNumeric"));          // tutar iskontosu: oransız
        Assert.Equal("İndirim", ac.Element(cbc + "AllowanceChargeReason")!.Value);
        Assert.Equal("C62", line.Element(cbc + "InvoicedQuantity")!.Attribute("unitCode")!.Value);
    }

    /// <summary>İnternet satışı (EDM taslak 4DE2CD58… kabul etti): WebsiteURI, ELEKTRONIK, Delivery + PaymentMeans TaxTotal'dan önce.</summary>
    [Fact]
    public void InternetSatisi_Bolumleri()
    {
        var web = new UblInternetSale("https://www.prodos.com.tr", "KREDIKARTI/BANKAKARTI", "48", null, null,
            new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 1), "VKN", "9990000013", "TEST KARGO A.S.");
        var inv = new UblInvoice(UblProfile.EArsivFatura, null, Guid.NewGuid(), new DateTime(2026, 10, 1, 6, 7, 29), Array.Empty<string>(),
            "ELEKTRONIK", "PBA000002639", null, Party("TCKN", "11111111111", null, "SATICI"), Party("TCKN", "11111111111", null, "TEST_CARI"),
            new[] { new UblTaxSubtotal(20, 100, 20) }, 100, 100, 120, 0, 120,
            new[] { new UblLine(1, 1, "C62", 100, null, 20, 20, "TEST-STOK", "ST06042", 100) }, InternetSale: web);
        var x = UblWriter.Write(inv);
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;
        Assert.Equal("https://www.prodos.com.tr", x.Root!.Element(cac + "AccountingSupplierParty")!.Element(cac + "Party")!.Element(cbc + "WebsiteURI")!.Value);
        var names = x.Root.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.True(names.IndexOf("AccountingCustomerParty") < names.IndexOf("Delivery"));
        Assert.True(names.IndexOf("Delivery") < names.IndexOf("PaymentMeans"));
        Assert.True(names.IndexOf("PaymentMeans") < names.IndexOf("TaxTotal"));
        Assert.Equal("48", x.Descendants(cbc + "PaymentMeansCode").Single().Value);
        Assert.Equal("2026-10-01", x.Descendants(cbc + "ActualDespatchDate").Single().Value);
        Assert.Equal("TEST KARGO A.S.", x.Descendants(cac + "CarrierParty").Single().Element(cac + "PartyName")!.Element(cbc + "Name")!.Value);
        Assert.Equal("", x.Root.Element(cbc + "ID")!.Value);   // taslak: numarayı EDM verir
    }

    [Fact]
    public void EFatura_VknAlici_PartyName_SendingTypeYok()
    {
        var inv = new UblInvoice(UblProfile.TicariFatura, "X", Guid.NewGuid(), DateTime.Now, Array.Empty<string>(), null, "008691", null,
            Party("TCKN", "11111111111", null, "SATICI"), Party("VKN", "1234567890", "ALICI A.Ş.", null),
            new[] { new UblTaxSubtotal(20, 90, 18) }, 100, 90, 108, 10, 108,
            new[] { new UblLine(1, 1, "C62", 90, new UblAllowance(0.1m, 10, 100), 20, 18, "TEST-STOK", "ST06042", 100) });
        var x = UblWriter.Write(inv);
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;
        var cust = x.Root!.Element(cac + "AccountingCustomerParty")!.Element(cac + "Party")!;
        Assert.Equal("ALICI A.Ş.", cust.Element(cac + "PartyName")!.Element(cbc + "Name")!.Value);
        Assert.Null(cust.Element(cac + "Person"));
        Assert.DoesNotContain(x.Root.Elements(cac + "AdditionalDocumentReference"), r => r.Element(cbc + "DocumentTypeCode")?.Value == "SendingType");
        Assert.Equal("0.1", x.Descendants(cbc + "MultiplierFactorNumeric").Single().Value);
    }
}
