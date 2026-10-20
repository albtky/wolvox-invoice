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

    [Fact]
    public void SaticiBilgileri_PartyAltindaYoksaImzalayanTarafVeTescilAdresindenAlinir()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                     xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                     xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
              <cbc:ProfileID>TICARIFATURA</cbc:ProfileID><cbc:InvoiceTypeCode>SATIS</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>TRY</cbc:DocumentCurrencyCode>
              <cac:Signature>
                <cac:SignatoryParty>
                  <cac:PartyIdentification><cbc:ID schemeID="VKN">1234567890</cbc:ID></cac:PartyIdentification>
                  <cac:PostalAddress><cbc:StreetName>İmza Sk.</cbc:StreetName><cbc:CitySubdivisionName>Gebze</cbc:CitySubdivisionName><cbc:CityName>Kocaeli</cbc:CityName></cac:PostalAddress>
                  <cac:Contact><cbc:Telephone>02623334455</cbc:Telephone><cbc:ElectronicMail>imza@ornek.com</cbc:ElectronicMail></cac:Contact>
                </cac:SignatoryParty>
              </cac:Signature>
              <cac:AccountingSupplierParty><cac:Party>
                <cac:PartyIdentification><cbc:ID schemeID="VKN">1234567890</cbc:ID></cac:PartyIdentification>
                <cac:PartyLegalEntity><cbc:RegistrationName>TESCİL ÜNVANI A.Ş.</cbc:RegistrationName></cac:PartyLegalEntity>
              </cac:Party></cac:AccountingSupplierParty>
            </Invoice>
            """);
        var inv = IncomingInvoiceParser.Parse(xml);
        Assert.Equal("TESCİL ÜNVANI A.Ş.", inv.SupplierName);                 // PartyName yok → tescil ünvanı
        Assert.Equal("İmza Sk.", inv.Supplier!.Address);                       // Party adresi yok → imzalayan taraf (aynı VKN)
        Assert.Equal("Kocaeli", inv.Supplier.City);
        Assert.Equal("Gebze", inv.Supplier.District);
        Assert.Equal("02623334455", inv.Supplier.Phone);
        Assert.Equal("imza@ornek.com", inv.Supplier.Email);
    }

    [Fact]
    public void SaticiBilgileri_BaskaFirmaninImzalayanTarafiKullanilmaz()
    {
        var xml = Encoding.UTF8.GetBytes("""
            <Invoice xmlns="urn:oasis:names:specification:ubl:schema:xsd:Invoice-2"
                     xmlns:cac="urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2"
                     xmlns:cbc="urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2">
              <cbc:InvoiceTypeCode>SATIS</cbc:InvoiceTypeCode><cbc:DocumentCurrencyCode>TRY</cbc:DocumentCurrencyCode>
              <cac:Signature><cac:SignatoryParty>
                <cac:PartyIdentification><cbc:ID schemeID="VKN">9999999999</cbc:ID></cac:PartyIdentification>
                <cac:Contact><cbc:Telephone>02621112233</cbc:Telephone></cac:Contact>
              </cac:SignatoryParty></cac:Signature>
              <cac:AccountingSupplierParty><cac:Party>
                <cac:PartyIdentification><cbc:ID schemeID="VKN">1234567890</cbc:ID></cac:PartyIdentification>
                <cac:PartyName><cbc:Name>SATICI A.Ş.</cbc:Name></cac:PartyName>
              </cac:Party></cac:AccountingSupplierParty>
            </Invoice>
            """);
        var s = IncomingInvoiceParser.Parse(xml).Supplier!;
        Assert.Null(s.Phone);                                                  // imzalayan başka VKN: satıcının bilgisi değil
    }

    [Theory]
    [InlineData("2623333333", "02623333333")]
    [InlineData("0262 333 33 33", "02623333333")]
    [InlineData("+90 532 123 45 67", "05321234567")]
    [InlineData("905321234567", "05321234567")]
    [InlineData("333 33 33", "3333333")]             // alan kodu eksik (7-9 hane): yazılır, kullanıcı formda alan kodunu ekler
    [InlineData("444 12 34", "4441234")]
    [InlineData("12 34", null)]                      // 7 haneden kısa: anlamlı değil
    [InlineData("", null)]
    [InlineData(null, null)]
    public void TelefonOnerisi_NormallesirGecersizseBos(string? raw, string? expected) =>
        Assert.Equal(expected, Wolvox.Invoice.Core.Cards.CardValidator.PhoneOrNull(raw));

    [Theory]
    [InlineData("Muhasebe@Ornek.com.tr", "muhasebe@ornek.com.tr")]
    [InlineData("  a@b.co ", "a@b.co")]
    [InlineData("gecersiz", null)]
    [InlineData("a@b", null)]
    [InlineData("iki@adres.com;uc@adres.com", "iki@adres.com")]   // birden çok adres: ilk geçerli olan
    [InlineData("gecersiz; Ikinci@Adres.com", "ikinci@adres.com")]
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
