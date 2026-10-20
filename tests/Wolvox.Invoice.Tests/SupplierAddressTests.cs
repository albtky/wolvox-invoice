using System.Text;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>Gelen e-fatura satıcı adresi: tutarsız UBL alanlarını il/ilçe/mahalle olarak ayırma ve HTML (PDF kaynağı) yedeği.</summary>
public class SupplierAddressTests
{
    [Theory]
    // gerçek örnek (KBE…056): ilçe alanında "MAHALLE / İLÇE"
    [InlineData("KADIKÖY MAH.  / İZMİT", "KOCAELİ", "KADIKÖY MAH.", "İZMİT", "KOCAELİ")]
    [InlineData("İzmit", "Kocaeli", null, "İzmit", "Kocaeli")]                           // düzgün alanlar aynen
    [InlineData("Atatürk Mahallesi", "İstanbul", "Atatürk Mahallesi", null, "İstanbul")]    // yalnız mahalle: ilçe bilinmez, uydurulmaz
    [InlineData("Şişli", "ŞİŞLİ/ İSTANBUL", null, "Şişli", "İSTANBUL")]                    // il alanında "İLÇE/ İL"
    [InlineData(null, "İZMİT/ KOCAELİ", null, "İZMİT", "KOCAELİ")]
    [InlineData("İstanbul", "Beşiktaş", null, "Beşiktaş", "İstanbul")]                     // il/ilçe ters yazılmış
    [InlineData("A MAH. / B MAH. / ŞİŞLİ", "İstanbul", "A MAH. B MAH.", "ŞİŞLİ", "İstanbul")]
    [InlineData(null, null, null, null, null)]
    public void IlIlceMahalleAyirma(string? subdivision, string? city, string? mahalle, string? district, string? cityOut)
    {
        var r = SupplierAddress.Split(subdivision, city);
        Assert.Equal(mahalle, r.Mahalle);
        Assert.Equal(district, r.District);
        Assert.Equal(cityOut, r.City);
    }

    [Fact]
    public void Iller_81VeTurkceHarfFarkiYokSayilir()
    {
        Assert.True(SupplierAddress.IsProvince("İSTANBUL")); Assert.True(SupplierAddress.IsProvince("Istanbul")); Assert.True(SupplierAddress.IsProvince("ŞANLIURFA"));
        Assert.True(SupplierAddress.IsProvince("Iğdır")); Assert.True(SupplierAddress.IsProvince("kahramanmaraş")); Assert.True(SupplierAddress.IsProvince("Afyon"));
        Assert.False(SupplierAddress.IsProvince("Şişli")); Assert.False(SupplierAddress.IsProvince("İzmit")); Assert.False(SupplierAddress.IsProvince(null));
        Assert.True(SupplierAddress.IsMahalle("KADIKÖY MAH.")); Assert.True(SupplierAddress.IsMahalle("Atatürk Mahallesi")); Assert.False(SupplierAddress.IsMahalle("Mahmutbey"));
    }

    [Fact]
    public void UblAyristirici_MahalleIlcedeGelenGondericidenDogruAlanlari()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                     xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                     xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
              <cbc:InvoiceTypeCode>SATIS</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>TRY</cbc:DocumentCurrencyCode>
              <cac:AccountingSupplierParty><cac:Party>
                <cac:PartyIdentification><cbc:ID schemeID="VKN">1234567890</cbc:ID></cac:PartyIdentification>
                <cac:PartyName><cbc:Name>KOBAS A.Ş.</cbc:Name></cac:PartyName>
                <cac:PostalAddress><cbc:StreetName>BAYCAN SOK.</cbc:StreetName><cbc:BuildingNumber>11</cbc:BuildingNumber>
                  <cbc:CitySubdivisionName>KADIKÖY MAH.  / İZMİT</cbc:CitySubdivisionName><cbc:CityName>KOCAELİ</cbc:CityName></cac:PostalAddress>
              </cac:Party></cac:AccountingSupplierParty>
            </Invoice>
            """);
        var s = IncomingInvoiceParser.Parse(xml).Supplier!;
        Assert.Equal("İZMİT", s.District);                                   // "KADIKÖY MAH. / İZMİT" değil
        Assert.Equal("KOCAELİ", s.City);
        Assert.Equal("KADIKÖY MAH. BAYCAN SOK. No: 11", s.Address);          // mahalle adrese
    }

    // EDM HTML görünümü (PDF ile aynı şablon): üç gerçek biçim (bilgiler örnek değerlerle değiştirildi)
    private const string VatanStyle = """
        <html><head><style>.x{}</style></head><body><table><tr><td>e-Fatura</td></tr>
        <tr><td>ÖRNEK BİLGİSAYAR ANONİM ŞİRKETİ</td></tr>
        <tr><td>İzzet Paşa Mah. Yeni Yol Cad. Nurol Tower İç Kapı No:301 No:3</td></tr>
        <tr><td>34000 Şişli/ İstanbul</td></tr>
        <tr><td>Web Sitesi: http://www.ornek.com</td></tr>
        <tr><td>Ticaret Sicil No:1234-5</td></tr><tr><td>Vergi Dairesi: Büyük Mükellefler</td></tr><tr><td>VKN: 1234567890</td></tr></table></body></html>
        """;
    private const string KobasStyle = """
        <html><body><div>e-Fatura</div><div>ÖRNEK BÜRO MAKİNALARI LİMİTED ŞİRKETİ</div>
        <div>BAYCAN SOK. No:11</div><div>KADIKÖY MAH. / İZMİT/ KOCAELİ</div>
        <div>Web Sitesi: www.ornekburo.com</div><div>E-Posta: satis@ornekburo.com</div>
        <div>Vergi Dairesi: ALEMDAR VERGİ DAİRESİ MÜDÜRLÜĞÜ</div><div>VKN: 1234567890</div></body></html>
        """;
    private const string TtStyle = """
        <html><body><div>e-Fatura</div><div>{"vkntckn":"1","senaryo":"TEMELFATURA"}</div><div>TT ÖRNEK MOBİL A.Ş.</div>
        <div>Gayrettepe Mahallesi Yıldız Posta Caddesi No: 40 Bodrum Kat Oda No: 13 34349 Beşiktaş / İstanbul</div>
        <div>Tel: 444 1 500 Fax: 0212 478 68 78</div><div>Web: www.ornek.com.tr</div><div>E-Posta: INFO@ORNEK.COM.TR</div>
        <div>Vergi Dairesi: Büyük Mükellefler V. D. Başkanlığı</div><div>Vergi No: 1234567890</div></body></html>
        """;

    [Fact]
    public void HtmlYedegi_PostaKodluIlceSlashIl()
    {
        var s = IncomingHtmlSupplierParser.Parse(VatanStyle)!;
        Assert.Equal("Büyük Mükellefler", s.TaxOffice);
        Assert.Equal("İstanbul", s.City);
        Assert.Equal("Şişli", s.District);
        Assert.Equal("İzzet Paşa Mah. Yeni Yol Cad. Nurol Tower İç Kapı No:301 No:3", s.Address);
        Assert.Null(s.Phone); Assert.Null(s.Email);                              // faturada yok: uydurulmaz
    }

    [Fact]
    public void HtmlYedegi_MahalleIlceIlUcParcali()
    {
        var s = IncomingHtmlSupplierParser.Parse(KobasStyle)!;
        Assert.Equal("ALEMDAR VERGİ DAİRESİ MÜDÜRLÜĞÜ", s.TaxOffice);
        Assert.Equal("KOCAELİ", s.City);
        Assert.Equal("İZMİT", s.District);
        Assert.Equal("BAYCAN SOK. No:11 KADIKÖY MAH.", s.Address);
        Assert.Equal("satis@ornekburo.com", s.Email);
    }

    [Fact]
    public void HtmlYedegi_AdresVePostaKoduTekSatirdaTelefonEposta()
    {
        var s = IncomingHtmlSupplierParser.Parse(TtStyle)!;
        Assert.Equal("Beşiktaş", s.District);
        Assert.Equal("İstanbul", s.City);
        Assert.Equal("Gayrettepe Mahallesi Yıldız Posta Caddesi No: 40 Bodrum Kat Oda No: 13", s.Address);   // posta kodu adresten çıkar
        Assert.Equal("444 1 500", s.Phone);                                                                   // Fax değil
        Assert.Equal("INFO@ORNEK.COM.TR", s.Email);
        Assert.Equal("Büyük Mükellefler V. D. Başkanlığı", s.TaxOffice);
    }

    [Fact]
    public void HtmlYedegi_IlTanimlanamazsaIlIlceUydurulmaz()
    {
        var s = IncomingHtmlSupplierParser.Parse("<div>e-Fatura</div><div>FİRMA</div><div>Bir sokak no 5 Foo/ Bar</div><div>Tel: 0262 333 44 55</div>")!;
        Assert.Null(s.City); Assert.Null(s.District);                           // "Bar" il değil
        Assert.Equal("Bir sokak no 5 Foo/ Bar", s.Address);
        Assert.Equal("0262 333 44 55", s.Phone);
        Assert.Null(IncomingHtmlSupplierParser.Parse("<html><body></body></html>"));
    }

    [Fact]
    public void Tamamlama_UbldekiDoluDegerEzilmez()
    {
        var ubl = new IncomingSupplier("UBL VD", null, "KOCAELİ", null, null, "ubl@ornek.com");
        var html = new IncomingSupplier("HTML VD", "Html adres", "İSTANBUL", "ŞİŞLİ", "0212 111 22 33", "html@ornek.com");
        var m = IncomingHtmlSupplierParser.Fill(ubl, html)!;
        Assert.Equal("UBL VD", m.TaxOffice); Assert.Equal("KOCAELİ", m.City); Assert.Equal("ubl@ornek.com", m.Email);   // UBL öncelikli
        Assert.Equal("Html adres", m.Address); Assert.Equal("ŞİŞLİ", m.District); Assert.Equal("0212 111 22 33", m.Phone); // boşlar HTML'den
        Assert.Same(ubl, IncomingHtmlSupplierParser.Fill(ubl, null));
        Assert.True(IncomingHtmlSupplierParser.HasGaps(ubl));
        Assert.False(IncomingHtmlSupplierParser.HasGaps(m));
    }

    [Fact]
    public void SeriNumarasi_UrunAdindanFaturaNotuna()
    {
        const string monitor = "111279-MONİTÖR MSI 27 MAG 274QPF E20 2560x1440 (WQHD) 16:9 FLAT RAPID IPS 200Hz 0.5MS (Min.) FREESYNC PREMIUM PIVOT GAMING MONITOR - SN: CF6T016300730";
        var map = Wolvox.Invoice.Api.Web.IncomingPurchaseMapper.SerialNumberNote;
        Assert.Equal("SN: CF6T016300730", map([monitor]));
        Assert.Equal("SN: A1\nSN: B2", map(["Laptop S/N A1", null, "Telefon Seri No: B2", "Laptop S/N A1"]));      // yinelenen atlanır
        Assert.Equal("SN: X1\nSN: X2", map(["Tablet SN: X1, X2"]));                                           // virgüllü liste
        Assert.Null(map(["Kasa SNACK paketi", "Klavye", "SN kasa"]));                                          // sözcük, seri no değil
        Assert.Null(map([]));
    }

    [Fact]
    public void SatirAdiYalnizKodsa_AciklamaAdOlur_SeriNoUBLAlanlarindanGelir()
    {
        // Gerçek örnek (TDV…945): Item/Name = satıcı kodu, ad Item/Description'da, seri ItemInstance/SerialID ve satır notunda
        var xml = Encoding.UTF8.GetBytes("""
            <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                     xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                     xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
              <cbc:InvoiceTypeCode>SATIS</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>TRY</cbc:DocumentCurrencyCode>
              <cac:InvoiceLine><cbc:ID>1</cbc:ID><cbc:Note>SeriNo: GMV-E300-202608-263 Miktar:1</cbc:Note>
                <cbc:InvoicedQuantity unitCode="C62">1</cbc:InvoicedQuantity><cbc:LineExtensionAmount currencyID="TRY">4750.00</cbc:LineExtensionAmount>
                <cac:Item><cbc:Description>GAMMA SCREENS 300X225 MOTORLU PROJEKSİYON PERDESİ</cbc:Description><cbc:Name>SS-0082</cbc:Name>
                  <cac:SellersItemIdentification><cbc:ID>SS-0082</cbc:ID></cac:SellersItemIdentification>
                  <cac:ItemInstance><cbc:SerialID>GMV-E300-202608-263</cbc:SerialID></cac:ItemInstance></cac:Item>
                <cac:Price><cbc:PriceAmount currencyID="TRY">4750.0000</cbc:PriceAmount></cac:Price></cac:InvoiceLine>
            </Invoice>
            """);
        var l = IncomingInvoiceParser.Parse(xml).Lines.Single();
        Assert.Equal("SS-0082", l.Name);
        Assert.Equal("GAMMA SCREENS 300X225 MOTORLU PROJEKSİYON PERDESİ", l.DisplayName);
        Assert.Equal("GMV-E300-202608-263", l.Serial);
        // satır adı gerçek adsa açıklamaya dokunulmaz
        Assert.Equal("Monitör 27", (l with { Name = "Monitör 27", SellerCode = "M1", Description = "ayrıntı" }).DisplayName);
        // seri: UBL alanı + satır notu aynı numarayı verir, tek satır yazılır
        var map = Wolvox.Invoice.Api.Web.IncomingPurchaseMapper.SerialNumberNote;
        Assert.Equal("SN: GMV-E300-202608-263", map(["SN: " + l.Serial, l.Name, l.Description, l.Note]));
    }

    [Fact]
    public void HtmlIcerigi_DuzMetinVeZipten()
    {
        var html = Encoding.UTF8.GetBytes("<html>ŞİŞLİ</html>");
        Assert.Equal("<html>ŞİŞLİ</html>", Wolvox.Invoice.Api.Web.IncomingPurchaseService.ExtractHtml(html));
        using var ms = new MemoryStream();
        using (var zip = new System.IO.Compression.ZipArchive(ms, System.IO.Compression.ZipArchiveMode.Create, true))
        using (var w = new StreamWriter(zip.CreateEntry("fatura.html").Open(), new UTF8Encoding(false))) w.Write("<html>zip içi</html>");
        Assert.Equal("<html>zip içi</html>", Wolvox.Invoice.Api.Web.IncomingPurchaseService.ExtractHtml(ms.ToArray()));
        Assert.Null(Wolvox.Invoice.Api.Web.IncomingPurchaseService.ExtractHtml(null));
    }
}
