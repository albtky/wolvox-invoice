using System.Xml.Linq;
using Wolvox.Invoice.Adapters.Wolvox.Write;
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
    [InlineData(965125.3056, "DokuzyüzaltmışbeşbinYüzyirmibeş . ₺ Otuz . Kr")]   // PBB2026000000022: kuruş kesilir (31 değil)
    [InlineData(70000.0999, "Yetmişbin . ₺ Dokuz . Kr")]                          // PBE2026000000383
    [InlineData(1409.898, "BinDörtyüzdokuz . ₺ Seksendokuz . Kr")]                // PBE2026000000339
    public void TutarYaziyla_WolvoxBicimi(decimal amount, string expected) =>
        Assert.Equal(expected, TurkishAmountInWords.Format(amount));

    [Theory]
    [InlineData(3540.2496, "ÜçbinBeşyüzkırk . USD Yirmidört . $")]   // PBE2026000000423 (ödenecek 3540.25)
    [InlineData(1176, "BinYüzyetmişaltı . USD")]                       // PBE2026000000398
    [InlineData(288.08, "İkiyüzseksensekiz . USD Sekiz . $")]          // PBE2026000000396
    public void TutarYaziyla_Dolar(decimal amount, string expected) =>
        Assert.Equal(expected, TurkishAmountInWords.Format(amount, "USD"));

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

    private static Wolvox.Invoice.Adapters.Wolvox.Write.GoldenInvoiceReader.GoldenInvoice WolvoxEArsiv() => new(16044, new()
    {
        ["FATURA"] = new() { new()
        {
            ["EFATURA_TURU"] = 2, ["EFATURA_SENARYO"] = 1, ["EFATURA_GONDTIPI"] = 1, ["TARIHI"] = new DateTime(2026, 10, 1, 6, 11, 24),
            ["VADESI"] = new DateTime(2026, 10, 1), ["TOPLAM_GENEL_KPB"] = 120.0, ["TOPLAM_ALT_KPB"] = 100.0, ["TOPLAM_ARA_KPB"] = 100.0,
            ["TOPLAM_ISK_KPB"] = 0.0, ["ACIKLAMA"] = "TEST-STOK", ["E_MAIL"] = "test@test.com", ["VERGI_NO"] = "11111111111",
            ["TICARI_UNVANI"] = "TEST_CARI", ["FATURA_NO"] = "PBA000002640",
        } },
        ["FATURAHR"] = new() { new()
        {
            ["MIKTARI"] = 1.0, ["BIRIMI"] = "ADET", ["KPB_ARA_TUTAR"] = 100.0, ["KPB_TOPLAM_TUTAR"] = 100.0, ["KPB_KDVLI_TUTAR"] = 120.0,
            ["KDV_ORANI"] = 20.0, ["STOK_ADI"] = "TEST-STOK", ["STOKKODU"] = "ST06042", ["KPB_FIYATI"] = 100.0,
        } },
        ["FATURA_KDV"] = new() { new() { ["KDV_ORANI"] = 20.0, ["KDV_MATRAHI"] = 100.0, ["KDV_TUTARI"] = 20.0 } },
    });

    [Fact]
    public void InternetSatisiNotu_YalnizcaInternetSatisinda()
    {
        var supplier = Party("TCKN", "11111111111", null, "SATICI");
        var web = new UblInternetSale("https://www.prodos.com.tr", "KREDIKARTI/BANKAKARTI", "48", null, null,
            new DateOnly(2026, 10, 1), new DateOnly(2026, 10, 1), "VKN", "9990000013", "TEST KARGO A.S.");
        var opts = new Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Options(supplier, null, new[] { ("$", 49.0184m) });

        var normal = Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(WolvoxEArsiv(), opts);
        var internet = Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(WolvoxEArsiv(), opts with { InternetSale = web });

        Assert.DoesNotContain(Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.InternetSaleStatement, normal.Notes);
        Assert.Equal("KAGIT", normal.SendingType);
        Assert.Equal(Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.InternetSaleStatement, internet.Notes[^1]);
        Assert.Equal("ELEKTRONIK", internet.SendingType);
        Assert.Equal("YAZI_ILE:Yüzyirmi . ₺", internet.Notes[^2]);
    }

    /// <summary>16046 / PBE2025000000605: EFATURA_TIPI IADE → InvoiceTypeCode IADE + BillingReference (FATURA_TEVKIFAT_IADE).</summary>
    [Fact]
    public void IadeFaturasi_TipVeBillingReference()
    {
        var src = WolvoxEArsiv();
        src.Tables["FATURA"][0]["EFATURA_TIPI"] = "IADE";
        src.Tables["FATURA_TEVKIFAT_IADE"] = new() { new() { ["EVRAK_NO"] = "YZA2026000000001", ["TARIHI"] = new DateTime(2026, 9, 28) } };
        var ubl = Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src,
            new(Party("TCKN", "11111111111", null, "SATICI"), null, new[] { ("$", 49.0348m) }));
        var x = UblWriter.Write(ubl);
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;
        Assert.Equal("IADE", x.Root!.Element(cbc + "InvoiceTypeCode")!.Value);
        var r = x.Root.Element(cac + "BillingReference")!.Element(cac + "InvoiceDocumentReference")!;
        Assert.Equal("YZA2026000000001", r.Element(cbc + "ID")!.Value);
        Assert.Equal("2026-09-28", r.Element(cbc + "IssueDate")!.Value);
        Assert.Equal("IADE", r.Element(cbc + "DocumentTypeCode")!.Value);
        Assert.Equal("İade Edilen Fatura", r.Element(cbc + "DocumentType")!.Value);
        var names = x.Root.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.True(names.IndexOf("LineCountNumeric") < names.IndexOf("BillingReference"));
        Assert.True(names.IndexOf("BillingReference") < names.IndexOf("AdditionalDocumentReference"));

        src.Tables.Remove("FATURA_TEVKIFAT_IADE");
        Assert.Throws<InvalidOperationException>(() => Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src,
            new(Party("TCKN", "11111111111", null, "SATICI"), null, Array.Empty<(string, decimal)>())));
    }

    /// <summary>PBB2026000000024 (KDV dahil 1100): fiyat 3 hane KDV hariçten, satır/matrah/toplam 2 hane, satır KDV ham, başlık KDV 2 hane / alt toplam 4 hane.</summary>
    [Fact]
    public void TutarYuvarlama_WolvoxGibi()
    {
        var src = WolvoxEArsiv();
        var f = src.Tables["FATURA"][0];
        f["TOPLAM_ALT_KPB"] = 916.6666666666667; f["TOPLAM_ARA_KPB"] = 916.6666666666667; f["TOPLAM_GENEL_KPB"] = 1100.0;
        var h = src.Tables["FATURAHR"][0];
        h["KPB_FIYATI"] = 1100.0; h["KPB_KDV_HARICFY"] = 916.6666666666667; h["KPB_ARA_TUTAR"] = 916.6666666666667;
        h["KPB_TOPLAM_TUTAR"] = 916.6666666666667; h["KPB_KDVLI_TUTAR"] = 1100.0;
        src.Tables["FATURA_KDV"][0]["KDV_MATRAHI"] = 916.666666666667; src.Tables["FATURA_KDV"][0]["KDV_TUTARI"] = 183.3333;
        var x = UblWriter.Write(Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src,
            new(Party("TCKN", "11111111111", null, "SATICI"), null, Array.Empty<(string, decimal)>())));
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;
        var line = x.Root!.Element(cac + "InvoiceLine")!;
        Assert.Equal("916.667", line.Element(cac + "Price")!.Element(cbc + "PriceAmount")!.Value);
        Assert.Equal("916.67", line.Element(cbc + "LineExtensionAmount")!.Value);
        Assert.Equal("183.333333333333", line.Element(cac + "TaxTotal")!.Element(cbc + "TaxAmount")!.Value);
        var tax = x.Root.Element(cac + "TaxTotal")!;
        Assert.Equal("183.33", tax.Element(cbc + "TaxAmount")!.Value);
        Assert.Equal("183.3333", tax.Element(cac + "TaxSubtotal")!.Element(cbc + "TaxAmount")!.Value);
        Assert.Equal("916.67", tax.Element(cac + "TaxSubtotal")!.Element(cbc + "TaxableAmount")!.Value);
        Assert.Equal("1100", x.Root.Element(cac + "LegalMonetaryTotal")!.Element(cbc + "PayableAmount")!.Value);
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

    /// <summary>16016 → PBE2026000000423: USD belge; tutarlar *_DVZ'den, kur FATURA_KUR, başlık KDV alt toplamı TL / kur.</summary>
    [Fact]
    public void UsdBelge_PBE2026000000423()
    {
        var src = WolvoxEArsiv();
        var f = src.Tables["FATURA"][0];
        f["EFATURA_TURU"] = 1; f["EFATURA_SENARYO"] = 2; f["EFATURA_HESAP"] = 2; f["DOVIZ_KULLAN"] = 1; f["DOVIZ_BIRIMI"] = "$";
        f["VERGI_NO"] = TestData.ValidVkn; f["TOPLAM_ALT_KPB"] = 144200.0; f["TOPLAM_ARA_KPB"] = 144200.0; f["TOPLAM_GENEL_KPB"] = 173040.0;
        f["TOPLAM_ALT_DVZ"] = 2950.208; f["TOPLAM_ARA_DVZ"] = 2950.208; f["TOPLAM_GENEL_DVZ"] = 3540.2496; f["TOPLAM_ISK_DVZ"] = 0.0;
        var h = src.Tables["FATURAHR"][0];
        h["MIKTARI"] = 16.0; h["KPB_FIYATI"] = 9012.5; h["KPB_ARA_TUTAR"] = 144200.0; h["KPB_TOPLAM_TUTAR"] = 144200.0; h["KPB_KDVLI_TUTAR"] = 173040.0;
        h["DVZ_FIYATI"] = 184.388; h["DVZ_KDV_HARICFY"] = 184.388; h["DVZ_ARA_TUTAR"] = 2950.208; h["DVZ_TOPLAM_TUTAR"] = 2950.208; h["DVZ_KDVLI_TUTAR"] = 3540.2496;
        src.Tables["FATURA_KDV"][0]["KDV_MATRAHI"] = 144200.0; src.Tables["FATURA_KDV"][0]["KDV_TUTARI"] = 28840.0;
        src.Tables["FATURA_KUR"] = new() { new() { ["DOVIZ_BIRIMI"] = "$", ["DOVIZ_ALIS"] = 48.878, ["DOVIZ_SATIS"] = 48.878 } };

        var ubl = Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src,
            new(Party("TCKN", "11111111111", null, "SATICI"), null, Array.Empty<(string, decimal)>()));
        var x = UblWriter.Write(ubl);
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;
        Assert.Equal("USD", x.Root!.Element(cbc + "DocumentCurrencyCode")!.Value);
        var names = x.Root.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal(names.IndexOf("AccountingCustomerParty") + 1, names.IndexOf("PricingExchangeRate"));
        Assert.Equal(names.IndexOf("PricingExchangeRate") + 1, names.IndexOf("TaxTotal"));
        var fx = x.Root.Element(cac + "PricingExchangeRate")!;
        Assert.Equal(new[] { "USD", "TRY", "48.878" }, fx.Elements().Select(e => e.Value));
        var tax = x.Root.Element(cac + "TaxTotal")!;
        Assert.Equal("590.04", tax.Element(cbc + "TaxAmount")!.Value);
        Assert.Equal("2950.2", tax.Element(cac + "TaxSubtotal")!.Element(cbc + "TaxableAmount")!.Value);
        Assert.Equal("590.040509022464", tax.Element(cac + "TaxSubtotal")!.Element(cbc + "TaxAmount")!.Value);
        Assert.Equal("USD", tax.Element(cbc + "TaxAmount")!.Attribute("currencyID")!.Value);
        var line = x.Root.Element(cac + "InvoiceLine")!;
        Assert.Equal("2950.21", line.Element(cbc + "LineExtensionAmount")!.Value);
        Assert.Equal("590.0416", line.Element(cac + "TaxTotal")!.Element(cbc + "TaxAmount")!.Value);
        Assert.Equal("184.388", line.Element(cac + "Price")!.Element(cbc + "PriceAmount")!.Value);
        Assert.Equal("3540.25", x.Root.Element(cac + "LegalMonetaryTotal")!.Element(cbc + "PayableAmount")!.Value);
        Assert.Contains("YAZI_ILE:ÜçbinBeşyüzkırk . USD Yirmidört . $", ubl.Notes);
    }

    private const string ExampleIban = "TR330006100519786457841326";   // yayımlanmış örnek IBAN (gerçek hesap değil)

    /// <summary>KAMU (PBE2026000000401–427): profil KAMU, BuyerCustomerParty + PaymentMeans 30/IBAN, AccountingCustomerParty'den sonra.</summary>
    [Fact]
    public void Kamu_AliciKurumVeIban()
    {
        var src = WolvoxEArsiv();
        var f = src.Tables["FATURA"][0];
        f["EFATURA_TURU"] = 1; f["VERGI_NO"] = TestData.ValidVkn; f["EFATURA_HBIRIMI_VERGINO"] = TestData.ValidVkn;
        var kamu = new UblKamu(TestData.ValidVkn, "TEST KURUM", "İZMİT", "KOCAELİ", new UblPayeeAccount(ExampleIban));
        var opts = new Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Options(Party("TCKN", "11111111111", null, "SATICI"), null,
            Array.Empty<(string, decimal)>(), Kamu: kamu);
        var x = UblWriter.Write(Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src, opts));
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;

        Assert.Equal("KAMU", x.Root!.Element(cbc + "ProfileID")!.Value);
        var names = x.Root.Elements().Select(e => e.Name.LocalName).ToList();
        Assert.Equal(names.IndexOf("AccountingCustomerParty") + 1, names.IndexOf("BuyerCustomerParty"));
        Assert.Equal(names.IndexOf("BuyerCustomerParty") + 1, names.IndexOf("PaymentMeans"));
        Assert.Equal(names.IndexOf("PaymentMeans") + 1, names.IndexOf("TaxTotal"));
        var buyer = x.Root.Element(cac + "BuyerCustomerParty")!.Element(cac + "Party")!;
        Assert.Equal(new[] { "PartyIdentification", "PartyName", "PostalAddress" }, buyer.Elements().Select(e => e.Name.LocalName));
        Assert.Equal(new[] { "BuildingName=", "CitySubdivisionName=İZMİT", "CityName=KOCAELİ", "Country=Türkiye" },
            buyer.Element(cac + "PostalAddress")!.Elements().Select(e => $"{e.Name.LocalName}={e.Value}"));
        var pm = x.Root.Element(cac + "PaymentMeans")!;
        Assert.Equal("30", pm.Element(cbc + "PaymentMeansCode")!.Value);
        Assert.Equal(ExampleIban, pm.Element(cac + "PayeeFinancialAccount")!.Element(cbc + "ID")!.Value);
        Assert.Equal("TRY", pm.Element(cac + "PayeeFinancialAccount")!.Element(cbc + "CurrencyCode")!.Value);

        // Ticari senaryoda harcama birimi yok sayılır (16031 → PBE2026000000429 TICARIFATURA)
        f["EFATURA_SENARYO"] = 2;
        Assert.Equal(UblProfile.TicariFatura, Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src, opts).Profile);
    }

    [Fact]
    public void Kamu_DogrulanmamisDurumlar_Durur()
    {
        var src = WolvoxEArsiv();
        var f = src.Tables["FATURA"][0];
        f["EFATURA_TURU"] = 1; f["VERGI_NO"] = TestData.ValidVkn; f["EFATURA_HBIRIMI_VERGINO"] = TestData.ValidVkn;
        var opts = new Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Options(Party("TCKN", "11111111111", null, "SATICI"), null,
            Array.Empty<(string, decimal)>());
        Assert.Throws<InvalidOperationException>(() => Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src, opts));  // IBAN/kurum yok
        f["EFATURA_HBIRIMI_VERGINO"] = "9990000013";   // harcama birimi ≠ cari (14963)
        Assert.Throws<NotSupportedException>(() => Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src, opts));
    }

    [Fact]
    public void TrIbanKontrolu()
    {
        Assert.True(EdmLocalConfig.IsValidTrIban(ExampleIban));
        Assert.False(EdmLocalConfig.IsValidTrIban("TR330006100519786457841327"));   // kontrol hanesi bozuk
        Assert.False(EdmLocalConfig.IsValidTrIban("DE89370400440532013000"));
    }

    /// <summary>16017 → PBE2026000000424: alıcı cari kartından, adresteki satır sonu tek boşluk; satır KDV'si double farkı (33.3333333333333).</summary>
    [Fact]
    public void Alici_CariKartindan_AdresTekSatir_SatirKdvDouble()
    {
        var src = WolvoxEArsiv();
        var h = src.Tables["FATURAHR"][0];
        h["KPB_TOPLAM_TUTAR"] = 166.66666666666666; h["KPB_KDVLI_TUTAR"] = 200.0;
        var card = new CustomerDetails(1, "PBE1624", "TEST_CARI KART", null, null, null, "11111111111", "ALEMDAR",
            "2620000000", "Adres: Test Mah.\r\nTelefon: 0262", "KOCAELİ", "İZMİT", "TÜRKİYE", "kart@test.com",
            false, null, null, 2, 1, 1, 1);
        var ubl = Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src,
            new(Party("TCKN", "11111111111", null, "SATICI"), null, Array.Empty<(string, decimal)>(), CustomerCard: card));
        Assert.Equal("TEST_CARI KART", ubl.Customer.FirstName);
        Assert.Equal("ALEMDAR", ubl.Customer.TaxOffice);
        Assert.Equal("Adres: Test Mah. Telefon: 0262", ubl.Customer.Address.StreetName);
        Assert.Equal("İZMİT", ubl.Customer.Address.CitySubdivisionName);
        Assert.Equal("33.3333333333333", UblWriter.Num(ubl.Lines[0].VatAmount));

        // Faturadaki kimlik kartla uyuşmazsa durur
        Assert.Throws<InvalidOperationException>(() => Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src,
            new(Party("TCKN", "11111111111", null, "SATICI"), null, Array.Empty<(string, decimal)>(), CustomerCard: card with { TcNumber = "22222222222" })));
    }
}
