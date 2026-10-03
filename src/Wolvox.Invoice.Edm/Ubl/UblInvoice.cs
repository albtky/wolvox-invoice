namespace Wolvox.Invoice.Edm.Ubl;

// UBL-TR 1.2 fatura modeli. Alanlar ve sıraları WOLVOX'un EDM'ye gönderdiği referans XML'lerden
// (docs/edm-integration.md "Referans UBL") çıkarıldı; yalnızca doğrulanmış yapılar modellenir.

public enum UblProfile { EArsivFatura, TemelFatura, TicariFatura, Kamu }

public sealed record UblAddress(
    string? StreetName, string? CitySubdivisionName, string? CityName, string? Country,
    string? Room = null, string? BlockName = null, string? BuildingName = null, string? BuildingNumber = null,
    string? PostalZone = null, string? Region = null, string? District = null);

/// <summary>Taraf. VKN → PartyName; TCKN → Person (FirstName/FamilyName).</summary>
public sealed record UblParty(
    string SchemeId,            // VKN | TCKN
    string Id,
    string? PartyName,
    string? FirstName,
    string? FamilyName,
    UblAddress Address,
    string? TaxOffice,
    string? Phone,
    string? Email,
    string? Website = null,
    string? Fax = null,
    bool AddressHasIdElement = false);   // WOLVOX alıcı adresine boş <cbc:ID/> ekliyor, satıcıya eklemiyor

/// <summary>Satır indirimi. Oranlı iskontoda MultiplierFactorNumeric (0.1 = %10) yazılır.</summary>
public sealed record UblAllowance(decimal? Rate, decimal Amount, decimal BaseAmount);

public sealed record UblLine(
    int No,
    decimal Quantity,
    string UnitCode,            // UN/ECE Rec 20 (ADET → C62)
    decimal LineExtension,      // indirim sonrası
    UblAllowance? Allowance,
    decimal VatRate,
    decimal VatAmount,
    string ItemName,
    string? ItemCode,
    decimal Price,
    string? Note = null);

public sealed record UblTaxSubtotal(decimal Rate, decimal Taxable, decimal Tax);

public sealed record UblXslt(Guid Id, DateOnly IssueDate, byte[] Content);

/// <summary>İadeye konu fatura (BillingReference/InvoiceDocumentReference; WOLVOX: DocumentTypeCode IADE, "İade Edilen Fatura").</summary>
public sealed record UblBillingReference(string Id, DateOnly IssueDate);

/// <summary>
/// İnternet satışı (GİB e-Arşiv kılavuzu): satıcı WebsiteURI, PaymentMeans (kod + ödeme tarihi [+ açıklama]),
/// Delivery (CarrierParty + Despatch/ActualDespatchDate). WOLVOX'ta referansı yok; EDM doğrulamasıyla teyit edilir.
/// </summary>
public sealed record UblInternetSale(
    string WebAddress,
    string PaymentMethod,        // KREDIKARTI/BANKAKARTI | EFT/HAVALE | KAPIDAODEME | ODEMEARACISI | DIGER
    string PaymentMeansCode,     // 48 | 30 | 10 | 1 | 97
    string? PaymentIntermediary,
    string? PaymentNote,
    DateOnly PaymentDate,
    DateOnly ShipmentDate,
    string CarrierSchemeId,      // VKN | TCKN
    string CarrierId,
    string CarrierName);

/// <summary>Ödemenin yapılacağı firma hesabı (PaymentMeans 30 + PayeeFinancialAccount). Firma sabiti; git dışı config/edm-kamu.local.json.</summary>
public sealed record UblPayeeAccount(string Iban, string Currency = "TRY");

/// <summary>
/// KAMU profili (PBE2026000000401–427): alıcı kurum = BuyerCustomerParty (VKN, ad, ilçe/il, ülke "Türkiye"; vergi dairesi/iletişim yok)
/// + PaymentMeans 30 / IBAN. WOLVOX kurum bilgisini harcama birimi VKN'sinin cari kartından alıyor (CARI.ILCESI_1, PBE2026000000419).
/// </summary>
public sealed record UblKamu(string BuyerVkn, string BuyerName, string? BuyerDistrict, string? BuyerCity, UblPayeeAccount Account);

/// <summary>Döviz belge kuru (PricingExchangeRate; PBE2026000000423: USD → TRY, 48.878 = FATURA_KUR satış).</summary>
public sealed record UblExchangeRate(string SourceCurrency, string TargetCurrency, decimal Rate);

public sealed record UblInvoice(
    UblProfile Profile,
    string? Id,                 // GİB no; null → EDM üretir (taslak yüklemede)
    Guid Uuid,
    DateTime IssueAt,
    IReadOnlyList<string> Notes,
    string? SendingType,        // yalnızca e-Arşiv: KAGIT | ELEKTRONIK
    string ErpNumber,           // EkPrm: WOLVOX FATURA_NO (iç numara)
    UblXslt? Xslt,
    UblParty Supplier,
    UblParty Customer,
    IReadOnlyList<UblTaxSubtotal> Taxes,
    decimal LineExtensionTotal, // brüt (indirim öncesi) satır toplamı
    decimal TaxExclusive,
    decimal TaxInclusive,
    decimal AllowanceTotal,
    decimal Payable,
    IReadOnlyList<UblLine> Lines,
    string Currency = "TRY",
    UblInternetSale? InternetSale = null,
    string InvoiceTypeCode = "SATIS",                          // SATIS | IADE
    IReadOnlyList<UblBillingReference>? BillingReferences = null,
    UblKamu? Kamu = null,                                      // yalnızca Profile = Kamu
    UblExchangeRate? ExchangeRate = null)                      // döviz belge (Currency ≠ TRY)
{
    /// <summary>Başlık KDV toplamı 2 hane (alt toplamlar 4 hane kalır; PBB2026000000024: 183.33 / 183.3333).</summary>
    public decimal TaxTotal => Math.Round(Taxes.Sum(t => t.Tax), 2, MidpointRounding.AwayFromZero);

    public static string ProfileId(UblProfile p) => p switch
    {
        UblProfile.EArsivFatura => "EARSIVFATURA",
        UblProfile.TemelFatura => "TEMELFATURA",
        UblProfile.TicariFatura => "TICARIFATURA",
        UblProfile.Kamu => "KAMU",
        _ => throw new ArgumentOutOfRangeException(nameof(p)),
    };
}
