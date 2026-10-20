using System.Text;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>Gelen e-faturadaki satıcı bilgileri (WOLVOX'ta cari yoksa "Cari ekle" formunu doldurur).</summary>
public class IncomingSupplierTests
{
    private static byte[] Ubl(string supplierParty) => Encoding.UTF8.GetBytes($"""
        <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                 xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                 xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
          <cbc:ProfileID>TICARIFATURA</cbc:ProfileID><cbc:ID>ABC2026000000001</cbc:ID><cbc:InvoiceTypeCode>SATIS</cbc:InvoiceTypeCode>
          <cbc:DocumentCurrencyCode>TRY</cbc:DocumentCurrencyCode>
          <cac:AccountingSupplierParty><cac:Party>{supplierParty}</cac:Party></cac:AccountingSupplierParty>
        </Invoice>
        """);

    [Fact]
    public void SaticiBilgileri_UnvanVergiDairesiAdresIlIlce()
    {
        var inv = IncomingInvoiceParser.Parse(Ubl("""
            <cac:PartyIdentification><cbc:ID schemeID="VKN">1234567890</cbc:ID></cac:PartyIdentification>
            <cac:PartyName><cbc:Name>ÖRNEK BİLİŞİM SAN. TİC. LTD. ŞTİ.</cbc:Name></cac:PartyName>
            <cac:PostalAddress>
              <cbc:StreetName>Atatürk Cad.</cbc:StreetName><cbc:BuildingName>Teknopark B Blok</cbc:BuildingName>
              <cbc:BuildingNumber>12</cbc:BuildingNumber><cbc:Room>5</cbc:Room><cbc:District>Yenimahalle</cbc:District>
              <cbc:CitySubdivisionName>İZMİT</cbc:CitySubdivisionName><cbc:CityName>KOCAELİ</cbc:CityName>
            </cac:PostalAddress>
            <cac:PartyTaxScheme><cac:TaxScheme><cbc:Name>KOCAELİ VERGİ DAİRESİ</cbc:Name></cac:TaxScheme></cac:PartyTaxScheme>
            <cac:Contact><cbc:Telephone>2623333333</cbc:Telephone><cbc:Telefax>2623333334</cbc:Telefax><cbc:ElectronicMail>Muhasebe@Ornek.com.tr</cbc:ElectronicMail></cac:Contact>
            """));
        Assert.Equal("1234567890", inv.SupplierTaxId);
        Assert.Equal("ÖRNEK BİLİŞİM SAN. TİC. LTD. ŞTİ.", inv.SupplierName);
        var s = inv.Supplier!;
        Assert.Equal("KOCAELİ VERGİ DAİRESİ", s.TaxOffice);
        Assert.Equal("Yenimahalle Atatürk Cad. Teknopark B Blok No: 12 Kapı: 5", s.Address);
        Assert.Equal("KOCAELİ", s.City);
        Assert.Equal("İZMİT", s.District);
        Assert.Equal("2623333333", s.Phone);                      // telefax değil, Telephone
        Assert.Equal("Muhasebe@Ornek.com.tr", s.Email);           // ham değer; forma giderken küçük harfe çevrilir
    }

    [Theory]
    [InlineData("2623333333", "02623333333")]
    [InlineData("0262 333 33 33", "02623333333")]
    [InlineData("+90 532 123 45 67", "05321234567")]
    [InlineData("905321234567", "05321234567")]
    [InlineData("333 33 33", null)]                  // alan kodu yok: 10 haneden az → forma yazılmaz
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TelefonOnerisi_NormallesirGecersizseBos(string? raw, string? expected) =>
        Assert.Equal(expected, Wolvox.Invoice.Core.Cards.CardValidator.PhoneOrNull(raw));

    [Theory]
    [InlineData("Muhasebe@Ornek.com.tr", "muhasebe@ornek.com.tr")]
    [InlineData("  a@b.co ", "a@b.co")]
    [InlineData("gecersiz", null)]
    [InlineData("a@b", null)]
    [InlineData("iki@adres.com;uc@adres.com", null)]  // birden çok adres: form geçersiz kalmasın
    [InlineData("cok.uzun.bir.eposta.adresi.cari.alanini.asiyor.cunku.altmis@ornek.com.tr", null)]   // E_MAIL 60 karakter
    [InlineData(null, null)]
    public void EpostaOnerisi_KucukHarfGecersizseBos(string? raw, string? expected) =>
        Assert.Equal(expected, Wolvox.Invoice.Core.Cards.CardValidator.EmailOrNull(raw));

    [Fact]
    public void SaticiBilgileri_EksikAlanlarNull_SahisSaticiAdiPersondan()
    {
        var inv = IncomingInvoiceParser.Parse(Ubl("""
            <cac:PartyIdentification><cbc:ID schemeID="TCKN">11111111111</cbc:ID></cac:PartyIdentification>
            <cac:Person><cbc:FirstName>Ali</cbc:FirstName><cbc:FamilyName>Veli</cbc:FamilyName></cac:Person>
            """));
        Assert.Equal("Ali Veli", inv.SupplierName);
        Assert.Null(inv.Supplier!.TaxOffice);
        Assert.Null(inv.Supplier.Address);
        Assert.Null(inv.Supplier.City);
        Assert.Null(inv.Supplier.District);
    }

    [Theory]
    [InlineData(null, 25, null)]
    [InlineData("   ", 25, null)]
    [InlineData("  KOCAELİ ", 25, "KOCAELİ")]
    [InlineData("ABCDEFGHIJKLMNOPQRSTUVWXYZ0123", 25, "ABCDEFGHIJKLMNOPQRSTUVWXY")]   // cari kartı il/ilçe alanı 25 karakter
    public void Kirpma_CariKartiAlanUzunluklari(string? value, int max, string? expected) =>
        Assert.Equal(expected, IncomingPurchaseService.Clip(value, max));
}
