using System.Globalization;
using System.Xml.Linq;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// <see cref="UblInvoice"/> → UBL-TR XML. Eleman sırası ve boş elemanlar WOLVOX'un EDM'ye gönderdiği
/// referanslarla aynı (PBA2026000000009, PBS2026000000125, PBE2026000000429, PBB2026000000024; KAMU PBE2026000000401).
/// İmza (ext:UBLExtensions içeriği, cac:Signature) gönderimde EDM tarafından eklenir; burada boş bırakılır.
/// </summary>
public static class UblWriter
{
    public static readonly XNamespace Inv = "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2";
    public static readonly XNamespace Cac = "urn:oasis:names:specification:ubl:schema:xsd:CommonAggregateComponents-2";
    public static readonly XNamespace Cbc = "urn:oasis:names:specification:ubl:schema:xsd:CommonBasicComponents-2";
    public static readonly XNamespace Ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private static readonly XNamespace Ds = "http://www.w3.org/2000/09/xmldsig#";
    private static readonly XNamespace Xades = "http://uri.etsi.org/01903/v1.3.2#";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private const string SchemaLocation =
        "urn:oasis:names:specification:ubl:schema:xsd:Invoice-2 D:/Mappings/CP/21/UBLTR_1.2.1_Paketi/xsdrt/maindoc/UBL-Invoice-2.1.xsd";

    public static XDocument Write(UblInvoice inv)
    {
        var date = inv.IssueAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var root = new XElement(Inv + "Invoice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac), new XAttribute(XNamespace.Xmlns + "cbc", Cbc),
            new XAttribute(XNamespace.Xmlns + "ds", Ds), new XAttribute(XNamespace.Xmlns + "ext", Ext),
            new XAttribute(XNamespace.Xmlns + "xades", Xades), new XAttribute(XNamespace.Xmlns + "xsi", Xsi),
            new XAttribute(Xsi + "schemaLocation", SchemaLocation),
            new XElement(Ext + "UBLExtensions", new XElement(Ext + "UBLExtension", new XElement(Ext + "ExtensionContent"))),
            B("UBLVersionID", "2.1"),
            B("CustomizationID", "TR1.2"),
            B("ProfileID", UblInvoice.ProfileId(inv.Profile)),
            B("ID", inv.Id ?? ""),
            B("CopyIndicator", "false"),
            B("UUID", inv.Uuid.ToString().ToUpperInvariant()),
            B("IssueDate", date),
            B("IssueTime", inv.IssueAt.ToString("HH:mm:ss", CultureInfo.InvariantCulture)),
            B("InvoiceTypeCode", inv.InvoiceTypeCode),
            inv.Notes.Select(n => B("Note", n)),
            B("DocumentCurrencyCode", inv.Currency),
            B("LineCountNumeric", inv.Lines.Count.ToString(CultureInfo.InvariantCulture)));

        // İade: BillingReference (UBL sırası: LineCountNumeric → BillingReference → AdditionalDocumentReference), PBE2025000000605
        foreach (var br in inv.BillingReferences ?? Array.Empty<UblBillingReference>())
            root.Add(A("BillingReference", A("InvoiceDocumentReference",
                B("ID", br.Id),
                B("IssueDate", br.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                B("DocumentTypeCode", "IADE"),
                B("DocumentType", "İade Edilen Fatura"))));

        if (inv.SendingType is not null)
            root.Add(A("AdditionalDocumentReference", B("ID", "0"), B("IssueDate", date),
                B("DocumentTypeCode", "SendingType"), B("DocumentType", inv.SendingType)));
        root.Add(A("AdditionalDocumentReference", B("ID", "1234"), B("IssueDate", date),
            B("DocumentTypeCode", "EkPrm"), B("DocumentType", inv.ErpNumber), B("DocumentDescription", "InvoiceID")));
        if (inv.Xslt is { } x)
            root.Add(A("AdditionalDocumentReference",
                B("ID", x.Id.ToString()),
                B("IssueDate", x.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                B("DocumentType", "XSLT"),
                B("DocumentDescription", "Otomatik üretilmiştir."),
                A("Attachment", new XElement(Cbc + "EmbeddedDocumentBinaryObject",
                    new XAttribute("mimeCode", "application/xml"), new XAttribute("encodingCode", "Base64"),
                    new XAttribute("characterSetCode", "UTF-8"), new XAttribute("filename", $"{inv.Id ?? inv.Uuid.ToString()}.xslt"),
                    Convert.ToBase64String(x.Content)))));

        var supplier = inv.InternetSale is { } web ? inv.Supplier with { Website = web.WebAddress } : inv.Supplier;
        root.Add(A("AccountingSupplierParty", Party(supplier)));
        root.Add(A("AccountingCustomerParty", Party(inv.Customer)));
        if (inv.Kamu is { } k)
        {
            // KAMU (PBE2026000000401): AccountingCustomerParty → BuyerCustomerParty → PaymentMeans → TaxTotal
            root.Add(A("BuyerCustomerParty", A("Party",
                A("PartyIdentification", new XElement(Cbc + "ID", new XAttribute("schemeID", "VKN"), k.BuyerVkn)),
                A("PartyName", B("Name", k.BuyerName)),
                A("PostalAddress",
                    B("BuildingName", ""),
                    B("CitySubdivisionName", k.BuyerDistrict ?? ""),
                    B("CityName", k.BuyerCity ?? ""),
                    A("Country", B("Name", "Türkiye"))))));
            root.Add(A("PaymentMeans",
                B("PaymentMeansCode", "30"),
                A("PayeeFinancialAccount", B("ID", k.Account.Iban), B("CurrencyCode", k.Account.Currency))));
        }
        if (inv.InternetSale is { } s)
        {
            // UBL 2.1 sırası: ... AccountingCustomerParty, Delivery, PaymentMeans, ..., TaxTotal
            root.Add(A("Delivery",
                A("CarrierParty",
                    A("PartyIdentification", new XElement(Cbc + "ID", new XAttribute("schemeID", s.CarrierSchemeId), s.CarrierId)),
                    s.CarrierSchemeId == "VKN" ? A("PartyName", B("Name", s.CarrierName)) : null,
                    A("PostalAddress", B("CitySubdivisionName", ""), B("CityName", ""), A("Country", B("Name", "Türkiye"))),
                    s.CarrierSchemeId == "TCKN" ? A("Person", B("FirstName", FirstName(s.CarrierName)), B("FamilyName", FamilyName(s.CarrierName))) : null),
                A("Despatch", B("ActualDespatchDate", s.ShipmentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)))));
            root.Add(A("PaymentMeans",
                B("PaymentMeansCode", s.PaymentMeansCode),
                B("PaymentDueDate", s.PaymentDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                s.PaymentMeansCode == "97" ? B("InstructionNote", s.PaymentNote ?? "") : null));
        }
        // Döviz belge (PBE2026000000423): UBL sırası … PaymentMeans → PricingExchangeRate → TaxTotal
        if (inv.ExchangeRate is { } fx)
            root.Add(A("PricingExchangeRate", B("SourceCurrencyCode", fx.SourceCurrency), B("TargetCurrencyCode", fx.TargetCurrency),
                B("CalculationRate", Num(fx.Rate))));
        root.Add(TaxTotal(inv.TaxTotal, inv.Taxes, inv.Currency));
        root.Add(A("LegalMonetaryTotal",
            M("LineExtensionAmount", inv.LineExtensionTotal, inv.Currency),
            M("TaxExclusiveAmount", inv.TaxExclusive, inv.Currency),
            M("TaxInclusiveAmount", inv.TaxInclusive, inv.Currency),
            inv.AllowanceTotal != 0 ? M("AllowanceTotalAmount", inv.AllowanceTotal, inv.Currency) : null,
            M("PayableAmount", inv.Payable, inv.Currency)));
        foreach (var l in inv.Lines) root.Add(Line(l, inv.Currency));

        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
    }

    private static XElement Party(UblParty p) => A("Party",
        B("WebsiteURI", p.Website ?? ""),
        A("PartyIdentification", new XElement(Cbc + "ID", new XAttribute("schemeID", p.SchemeId), p.Id)),
        p.PartyName is not null ? A("PartyName", B("Name", p.PartyName)) : null,
        A("PostalAddress",
            p.AddressHasIdElement ? B("ID", "") : null,
            B("Room", p.Address.Room ?? ""),
            B("StreetName", p.Address.StreetName ?? ""),
            B("BlockName", p.Address.BlockName ?? ""),
            B("BuildingName", p.Address.BuildingName ?? ""),
            B("BuildingNumber", p.Address.BuildingNumber ?? ""),
            B("CitySubdivisionName", p.Address.CitySubdivisionName ?? ""),
            B("CityName", p.Address.CityName ?? ""),
            B("PostalZone", p.Address.PostalZone ?? ""),
            B("Region", p.Address.Region ?? ""),
            B("District", p.Address.District ?? ""),
            A("Country", B("Name", p.Address.Country ?? ""))),
        A("PartyTaxScheme", A("TaxScheme", B("Name", p.TaxOffice ?? ""))),
        A("Contact", B("Telephone", p.Phone ?? ""), B("Telefax", p.Fax ?? ""), B("ElectronicMail", p.Email ?? "")),
        p.FirstName is not null || p.FamilyName is not null
            ? A("Person", B("FirstName", p.FirstName ?? ""), B("FamilyName", p.FamilyName ?? ""))
            : null);

    private static XElement TaxTotal(decimal total, IEnumerable<UblTaxSubtotal> subs, string cur) => A("TaxTotal",
        M("TaxAmount", total, cur),
        subs.Select(s => A("TaxSubtotal",
            M("TaxableAmount", s.Taxable, cur),
            M("TaxAmount", s.Tax, cur),
            B("Percent", Num(s.Rate)),
            A("TaxCategory", A("TaxScheme", B("Name", "KDV"), B("TaxTypeCode", "0015"))))));

    private static XElement Line(UblLine l, string cur) => A("InvoiceLine",
        B("ID", l.No.ToString(CultureInfo.InvariantCulture)),
        l.Note is not null ? B("Note", l.Note) : null,
        new XElement(Cbc + "InvoicedQuantity", new XAttribute("unitCode", l.UnitCode), Num(l.Quantity)),
        M("LineExtensionAmount", l.LineExtension, cur),
        l.Allowance is { } a
            ? A("AllowanceCharge",
                B("ChargeIndicator", "false"),
                B("AllowanceChargeReason", "İndirim"),
                a.Rate is { } r ? B("MultiplierFactorNumeric", Num(r)) : null,
                M("Amount", a.Amount, cur),
                M("BaseAmount", a.BaseAmount, cur))
            : null,
        TaxTotal(l.VatAmount, new[] { new UblTaxSubtotal(l.VatRate, l.LineExtension, l.VatAmount) }, cur),
        A("Item", B("Name", l.ItemName),
            l.ItemCode is not null ? A("SellersItemIdentification", B("ID", l.ItemCode)) : null),
        A("Price", M("PriceAmount", l.Price, cur)));

    private static string FirstName(string full) => full.Trim() is var t && t.LastIndexOf(' ') is var i and > 0 ? t[..i] : t;
    private static string FamilyName(string full) => full.Trim() is var t && t.LastIndexOf(' ') is var i and > 0 ? t[(i + 1)..] : ".";

    private static XElement A(string name, params object?[] content) => new(Cac + name, content.Where(c => c is not null));
    private static XElement B(string name, string value) => new(Cbc + name, value);
    private static XElement M(string name, decimal v, string cur) => new(Cbc + name, new XAttribute("currencyID", cur), Num(v));

    /// <summary>WOLVOX gibi: gereksiz sıfırsız, nokta ondalık ("100", "19.8", "916.67"); satır KDV'si 13 ondalığa kadar (33.3333333333333, PBE2026000000424).</summary>
    public static string Num(decimal v) => v.ToString("0.###############", CultureInfo.InvariantCulture);
}
