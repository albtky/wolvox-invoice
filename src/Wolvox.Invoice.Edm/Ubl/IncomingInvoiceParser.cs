using System.Globalization;
using System.Xml.Linq;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>Gelen e-faturanın (UBL-TR) alış faturası için gereken alanları.</summary>
public sealed record IncomingInvoice(
    string? Uuid, string? InvoiceNo, DateOnly? IssueDate, string? Profile, string? TypeCode, string Currency, decimal? ExchangeRate,
    string? SupplierTaxId, string? SupplierScheme, string? SupplierName,
    decimal LineExtension, decimal TaxExclusive, decimal TaxInclusive, decimal Allowance, decimal Payable, decimal VatTotal,
    IReadOnlyList<IncomingLine> Lines, IReadOnlyList<string> Unsupported,
    IncomingSupplier? Supplier = null);

/// <summary>
/// Satıcının e-faturadaki iletişim/vergi bilgileri (WOLVOX'ta cari yoksa "Cari ekle" formunu doldurmak için; yalnızca okuma).
/// Adres: mahalle + cadde + bina adı + "No: bina no" + "Kapı: oda". İl = CityName, ilçe = CitySubdivisionName.
/// </summary>
public sealed record IncomingSupplier(string? TaxOffice, string? Address, string? City, string? District, string? Phone = null, string? Email = null);

/// <summary>Gelen e-fatura satırı. Fiyat ve tutarlar belge para biriminde, KDV hariç.</summary>
public sealed record IncomingLine(
    int No, string? SellerCode, string? BuyerCode, string? Name, decimal Quantity, string? UnitCode,
    decimal Price, decimal LineAmount, decimal VatPercent, decimal VatAmount,
    string? Description = null, string? Serial = null, string? Note = null)
{
    /// <summary>
    /// Ekranda ve stok aramasında kullanılan ürün adı. Bazı gönderenlerde Item/Name yalnızca satıcı kodudur (SS-0082), gerçek ad
    /// Item/Description'dadır: ad satıcı koduyla aynı ya da tek sözcük ve açıklama daha uzunsa açıklama kullanılır.
    /// </summary>
    public string? DisplayName =>
        string.IsNullOrWhiteSpace(Description) ? Name
        : string.IsNullOrWhiteSpace(Name) ? Description
        : string.Equals(Name.Trim(), SellerCode?.Trim(), StringComparison.OrdinalIgnoreCase)
          || (!Name.Trim().Contains(' ') && Description.Trim().Length > Name.Trim().Length && Description.Trim().Contains(' ')) ? Description.Trim()
        : Name;
}

/// <summary>
/// Gelen e-fatura UBL'ini okur (yalnızca okuma; EDM'den gelen XML). Alış faturası olarak doğrulanmış durum: SATIS tipi, TRY ya da USD,
/// yalnızca KDV (0015), iskonto/tevkifat yok. Doğrulanmayanlar <see cref="IncomingInvoice.Unsupported"/> listesine yazılır
/// (iade/tevkifat/istisna/özel matrah, KDV dışı vergi, iskonto, EUR ve diğer dövizler) → işleme ekranı açık hata gösterir.
/// Referans: KBE2026000001056 (TICARIFATURA, 4 satır, C62, %20) ↔ WOLVOX alış 16013 (docs/wolvox-invoice-write-model.md §16).
/// </summary>
public static class IncomingInvoiceParser
{
    private static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    private static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";

    /// <summary>Alış faturasına çevrilebilen döviz kodları (WOLVOX'ta $ takipli cari; € satır modeli doğrulanmadı).</summary>
    public static readonly IReadOnlySet<string> SupportedCurrencies = new HashSet<string>(StringComparer.Ordinal) { "TRY", "USD" };

    public static IncomingInvoice Parse(byte[] xml)
    {
        XDocument doc;
        using (var ms = new MemoryStream(xml)) doc = XDocument.Load(ms);
        var root = doc.Root ?? throw new InvalidOperationException("UBL boş.");
        var unsupported = new List<string>();

        string? Txt(XElement? e) => e?.Value.Trim() is { Length: > 0 } v ? v : null;
        decimal Dec(XElement? e) => decimal.TryParse(e?.Value.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) ? v : 0m;

        var typeCode = Txt(root.Element(Cbc + "InvoiceTypeCode"))?.ToUpperInvariant();
        if (typeCode != "SATIS") unsupported.Add($"Fatura tipi {typeCode ?? "boş"} (yalnızca SATIŞ faturası alışa işlenebilir; iade/tevkifat/istisna doğrulanmadı).");
        var currency = Txt(root.Element(Cbc + "DocumentCurrencyCode"))?.ToUpperInvariant() ?? "TRY";
        if (!SupportedCurrencies.Contains(currency)) unsupported.Add($"Para birimi {currency} (yalnızca TL ve USD doğrulandı).");
        var rateEl = root.Element(Cac + "PricingExchangeRate");
        decimal? rate = rateEl is null ? null : Dec(rateEl.Element(Cbc + "CalculationRate")) is var r && r > 0 ? r : null;
        if (currency != "TRY" && rate is null) unsupported.Add("Dövizli faturada kur (PricingExchangeRate) yok.");

        var party = root.Element(Cac + "AccountingSupplierParty")?.Element(Cac + "Party");
        string? taxId = null, scheme = null;
        foreach (var id in party?.Elements(Cac + "PartyIdentification").Select(p => p.Element(Cbc + "ID")) ?? [])
        {
            var s = id?.Attribute("schemeID")?.Value;
            if (s is "VKN" or "TCKN") { taxId = Txt(id); scheme = s; break; }
        }
        var person = party?.Element(Cac + "Person");
        var personName = person is null ? null
            : string.Join(' ', new[] { Txt(person.Element(Cbc + "FirstName")), Txt(person.Element(Cbc + "FamilyName")) }.Where(x => x is not null)) is { Length: > 0 } pn ? pn : null;
        var name = Txt(party?.Element(Cac + "PartyName")?.Element(Cbc + "Name")) ?? personName
                   ?? Txt(party?.Element(Cac + "PartyLegalEntity")?.Element(Cbc + "RegistrationName"));   // ünvan PartyName'de yoksa tescil unvanı

        // Bilgi çoğu faturada Party altında; bazılarında imzalayan taraf (Signature/SignatoryParty, aynı VKN/TCKN) ya da tescil adresi (PartyLegalEntity) altında
        var signatory = root.Elements(Cac + "Signature").Select(s => s.Element(Cac + "SignatoryParty"))
            .FirstOrDefault(sp => sp is not null && taxId is not null
                && sp.Elements(Cac + "PartyIdentification").Any(pi => Txt(pi.Element(Cbc + "ID")) == taxId));
        bool HasAddress(XElement? a) => a is not null && new[] { "StreetName", "CityName", "CitySubdivisionName", "District" }.Any(n => Txt(a.Element(Cbc + n)) is not null);
        var addr = new[] { party?.Element(Cac + "PostalAddress"), party?.Element(Cac + "PartyLegalEntity")?.Element(Cac + "RegistrationAddress"),
            signatory?.Element(Cac + "PostalAddress") }.FirstOrDefault(HasAddress);
        string? A(string n) => Txt(addr?.Element(Cbc + n));
        // CitySubdivisionName bazı gönderenlerde "MAHALLE / İLÇE", CityName "İLÇE/ İL" gelir: mahalle adrese, ilçe ilçeye
        var (mahalle, district, cityName) = SupplierAddress.Split(A("CitySubdivisionName"), A("CityName"));
        var addressParts = new[] { mahalle, A("District") == mahalle ? null : A("District"), A("StreetName"), A("BuildingName"),
            A("BuildingNumber") is { } bn ? "No: " + bn : null, A("Room") is { } rm ? "Kapı: " + rm : null }.Where(x => x is not null);
        var supplier = new IncomingSupplier(
            Txt(party?.Element(Cac + "PartyTaxScheme")?.Element(Cac + "TaxScheme")?.Element(Cbc + "Name")),
            string.Join(' ', addressParts) is { Length: > 0 } adr ? adr : null,
            cityName, district,
            Txt(party?.Element(Cac + "Contact")?.Element(Cbc + "Telephone")) ?? Txt(signatory?.Element(Cac + "Contact")?.Element(Cbc + "Telephone")),
            Txt(party?.Element(Cac + "Contact")?.Element(Cbc + "ElectronicMail")) ?? Txt(signatory?.Element(Cac + "Contact")?.Element(Cbc + "ElectronicMail")));

        if (root.Elements(Cac + "WithholdingTaxTotal").Any()) unsupported.Add("Tevkifatlı fatura (doğrulanmadı).");
        if (root.Elements(Cac + "AllowanceCharge").Any(a => Dec(a.Element(Cbc + "Amount")) != 0)) unsupported.Add("Fatura altı iskonto/masraf (doğrulanmadı).");

        var lines = new List<IncomingLine>();
        var n = 0;
        foreach (var ln in root.Elements(Cac + "InvoiceLine"))
        {
            n++;
            var item = ln.Element(Cac + "Item");
            var qty = ln.Element(Cbc + "InvoicedQuantity");
            var subtotals = ln.Element(Cac + "TaxTotal")?.Elements(Cac + "TaxSubtotal").ToList() ?? [];
            var vat = subtotals.FirstOrDefault(s => TaxCode(s) == "0015");
            foreach (var other in subtotals.Where(s => TaxCode(s) is { } c && c != "0015").Select(TaxCode).Distinct())
                unsupported.Add($"{n}. satırda KDV dışı vergi ({other}) var (doğrulanmadı).");
            if (ln.Elements(Cac + "AllowanceCharge").Any(a => Dec(a.Element(Cbc + "Amount")) != 0)) unsupported.Add($"{n}. satırda iskonto/masraf var (doğrulanmadı).");
            if (ln.Elements(Cac + "WithholdingTaxTotal").Any()) unsupported.Add($"{n}. satırda tevkifat var (doğrulanmadı).");
            lines.Add(new IncomingLine(
                n,
                Txt(item?.Element(Cac + "SellersItemIdentification")?.Element(Cbc + "ID")),
                Txt(item?.Element(Cac + "BuyersItemIdentification")?.Element(Cbc + "ID")),
                Txt(item?.Element(Cbc + "Name")),
                Dec(qty), qty?.Attribute("unitCode")?.Value,
                Dec(ln.Element(Cac + "Price")?.Element(Cbc + "PriceAmount")),
                Dec(ln.Element(Cbc + "LineExtensionAmount")),
                vat is null ? 0m : Dec(vat.Element(Cbc + "Percent")),
                vat is null ? 0m : Dec(vat.Element(Cbc + "TaxAmount")),
                Txt(item?.Element(Cbc + "Description")),
                Txt(item?.Element(Cac + "ItemInstance")?.Element(Cbc + "SerialID")),
                Txt(ln.Element(Cbc + "Note"))));
        }
        if (lines.Count == 0) unsupported.Add("Faturada satır yok.");

        var tot = root.Element(Cac + "LegalMonetaryTotal");
        var vatTotal = root.Elements(Cac + "TaxTotal").SelectMany(t => t.Elements(Cac + "TaxSubtotal"))
            .Where(s => TaxCode(s) == "0015").Sum(s => Dec(s.Element(Cbc + "TaxAmount")));
        return new IncomingInvoice(
            Txt(root.Element(Cbc + "UUID")), Txt(root.Element(Cbc + "ID")),
            DateOnly.TryParseExact(Txt(root.Element(Cbc + "IssueDate")), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null,
            Txt(root.Element(Cbc + "ProfileID")), typeCode, currency, rate, taxId, scheme, name,
            Dec(tot?.Element(Cbc + "LineExtensionAmount")), Dec(tot?.Element(Cbc + "TaxExclusiveAmount")), Dec(tot?.Element(Cbc + "TaxInclusiveAmount")),
            Dec(tot?.Element(Cbc + "AllowanceTotalAmount")), Dec(tot?.Element(Cbc + "PayableAmount")), vatTotal,
            lines, unsupported.Distinct().ToList(), supplier);
    }

    private static string? TaxCode(XElement subtotal) =>
        subtotal.Element(Cac + "TaxCategory")?.Element(Cac + "TaxScheme")?.Element(Cbc + "TaxTypeCode")?.Value.Trim();

    /// <summary>UBL birim kodu → WOLVOX birim adı (bilgi amaçlı; satıra stok kartının birimi yazılır).</summary>
    public static string UnitName(string? code) => code switch
    {
        "C62" or "NIU" or "H87" => "ADET",
        "KGM" => "KG", "LTR" => "LT", "MTR" => "METRE", "MTK" => "M2", "BX" => "KUTU", "PA" => "PAKET", "SET" => "SET",
        null or "" => "ADET",
        _ => code,
    };
}
