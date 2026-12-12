using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace Wolvox.Invoice.Edm.Ubl;

public sealed record UblDespatchLine(string Name, string Code, decimal Quantity, string Unit);

public sealed record UblDespatchDoc(
    string? Id,                 // numarayı EDM verir; yüklemeden önce boş
    string Uuid,
    DateOnly IssueDate,
    string IssueTime,
    string? Note,
    UblParty Supplier,
    UblParty Customer,
    UblParty? Carrier,          // null: kendi aracımız (taşıyıcı = gönderici)
    string VehiclePlate,
    string DriverName,
    string DriverTc,
    UblAddress DeliveryAddress,
    DateOnly DispatchDate,
    string DispatchTime,
    IReadOnlyList<UblDespatchLine> Lines);

/// <summary>Okunan (gelen / giden) irsaliyenin özeti.</summary>
public sealed record ParsedDespatch(
    string? No, string Uuid, DateOnly IssueDate, string? SupplierTaxId, string? SupplierName, string? CustomerTaxId, string? CustomerName,
    string? Plate, string? Driver, IReadOnlyList<ParsedDespatchLine> Lines);

public sealed record ParsedDespatchLine(string? Name, string? Code, string? Quantity, string? UnitCode);

/// <summary>
/// e-İrsaliye UBL-TR 1.2.1 (DespatchAdvice): üretim ve okuma.
///
/// DİKKAT: eleman yapısı UBL 2.1 DespatchAdvice şemasına ve GİB e-İrsaliye düzenine göre yazıldı (PostalZone ve plaka yeri EDM'nin
/// gerçek hata iletilerine göre düzeltildi); gönderilmiş bir referans XML'le alan alan KARŞILAŞTIRILMADI. EDM'ye yalnızca TASLAK yüklenir.
/// </summary>
public static class UblDespatch
{
    public static readonly XNamespace Ns = "urn:oasis:names:specification:ubl:schema:xsd:DespatchAdvice-2";
    private static readonly XNamespace Cac = UblWriter.Cac;
    private static readonly XNamespace Cbc = UblWriter.Cbc;
    private static readonly XNamespace Ext = "urn:oasis:names:specification:ubl:schema:xsd:CommonExtensionComponents-2";
    private static readonly XNamespace Xsi = "http://www.w3.org/2001/XMLSchema-instance";
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static XDocument Write(UblDespatchDoc d)
    {
        var root = new XElement(Ns + "DespatchAdvice",
            new XAttribute(XNamespace.Xmlns + "cac", Cac.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "cbc", Cbc.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "ds", "http://www.w3.org/2000/09/xmldsig#"),
            new XAttribute(XNamespace.Xmlns + "ext", Ext.NamespaceName),
            new XAttribute(XNamespace.Xmlns + "xades", "http://uri.etsi.org/01903/v1.3.2#"),
            new XAttribute(XNamespace.Xmlns + "xsi", Xsi.NamespaceName),
            new XAttribute(Xsi + "schemaLocation", "urn:oasis:names:specification:ubl:schema:xsd:DespatchAdvice-2 UBL-DespatchAdvice-2.1.xsd"),
            new XElement(Ext + "UBLExtensions", new XElement(Ext + "UBLExtension", new XElement(Ext + "ExtensionContent"))),
            B("UBLVersionID", "2.1"),
            B("CustomizationID", "TR1.2.1"),
            B("ProfileID", "TEMELIRSALIYE"),
            B("ID", d.Id ?? ""),
            B("CopyIndicator", "false"),
            B("UUID", d.Uuid.ToUpperInvariant()),
            B("IssueDate", Date(d.IssueDate)),
            B("IssueTime", d.IssueTime),
            B("DespatchAdviceTypeCode", "SEVK"),
            Notes(d).Select(n => B("Note", n)),
            B("LineCountNumeric", d.Lines.Count.ToString(CultureInfo.InvariantCulture)),
            A("DespatchSupplierParty", A("Party", Party(d.Supplier))),
            A("DeliveryCustomerParty", A("Party", Party(d.Customer))),
            Shipment(d),
            d.Lines.Select((l, i) => A("DespatchLine",
                B("ID", (i + 1).ToString(CultureInfo.InvariantCulture)),
                new XElement(Cbc + "DeliveredQuantity", new XAttribute("unitCode", UnitCode(l.Unit)), Number(l.Quantity)),
                A("OrderLineReference", B("LineID", (i + 1).ToString(CultureInfo.InvariantCulture))),
                A("Item", B("Name", l.Name), A("SellersItemIdentification", B("ID", l.Code))))));
        return new XDocument(new XDeclaration("1.0", "UTF-8", null), root);
    }

    public static byte[] ToBytes(XDocument doc)
    {
        using var ms = new MemoryStream();
        using (var w = XmlWriter.Create(ms, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), Indent = false }))
            doc.Save(w);
        return ms.ToArray();
    }

    private static XElement Shipment(UblDespatchDoc d)
    {
        // GİB şematronu: şoför varsa plaka ShipmentStage/TransportMeans/RoadTransport/LicensePlateID (schemeID=PLAKA), DriverPerson'dan önce
        var (first, last) = SplitName(d.DriverName);
        var carrier = d.Carrier ?? d.Supplier with { TaxOffice = d.Supplier.TaxOffice, Phone = null, Email = null, Website = null };
        var dispatchDate = d.DispatchDate;
        var dispatchTime = d.DispatchTime;
        // Sevk anı irsaliye anından önce olamaz
        if (dispatchDate < d.IssueDate || (dispatchDate == d.IssueDate && string.CompareOrdinal(dispatchTime, d.IssueTime) < 0))
            (dispatchDate, dispatchTime) = (d.IssueDate, d.IssueTime);
        var a = d.DeliveryAddress;
        return A("Shipment",
            B("ID", "1"),
            A("ShipmentStage",
                A("TransportMeans", A("RoadTransport", new XElement(Cbc + "LicensePlateID", new XAttribute("schemeID", "PLAKA"), d.VehiclePlate))),
                A("DriverPerson", B("FirstName", first), B("FamilyName", last), B("Title", "Sürücü"), B("NationalityID", d.DriverTc))),
            A("Delivery",
                A("DeliveryAddress",
                    B("StreetName", a.StreetName ?? ""),
                    B("CitySubdivisionName", a.CitySubdivisionName ?? ""),
                    B("CityName", a.CityName ?? ""),
                    B("PostalZone", string.IsNullOrWhiteSpace(a.PostalZone) ? "00000" : a.PostalZone.Trim()),
                    A("Country", B("Name", a.Country ?? "Türkiye"))),
                A("CarrierParty", Party(carrier)),
                A("Despatch", B("ActualDespatchDate", Date(dispatchDate)), B("ActualDespatchTime", dispatchTime))));
    }

    private static IEnumerable<object> Party(UblParty p)
    {
        yield return A("PartyIdentification", new XElement(Cbc + "ID", new XAttribute("schemeID", p.SchemeId), p.Id));
        if (p.PartyName is { } name) yield return A("PartyName", B("Name", name));
        yield return A("PostalAddress",
            B("StreetName", p.Address.StreetName ?? ""),
            B("CitySubdivisionName", p.Address.CitySubdivisionName ?? ""),
            B("CityName", p.Address.CityName ?? ""),
            A("Country", B("Name", p.Address.Country ?? "Türkiye")));
        if (!string.IsNullOrEmpty(p.TaxOffice)) yield return A("PartyTaxScheme", A("TaxScheme", B("Name", p.TaxOffice)));
        if (!string.IsNullOrEmpty(p.Phone) || !string.IsNullOrEmpty(p.Email))
            yield return A("Contact", B("Telephone", p.Phone ?? ""), B("ElectronicMail", p.Email ?? ""));
        if (p.FirstName is not null || p.FamilyName is not null)
            yield return A("Person", B("FirstName", p.FirstName ?? ""), B("FamilyName", p.FamilyName ?? ""));
    }

    /// <summary>Kullanıcı notu + kalem sayısı ve birim bazında toplam miktar (birimler ayrı toplanır).</summary>
    public static IReadOnlyList<string> Notes(UblDespatchDoc d)
    {
        var notes = (d.Note ?? "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (d.Lines.Count == 0) return notes;
        notes.Add("Toplam Kalem: " + d.Lines.Select(l => l.Code.ToUpper(Tr)).Distinct().Count().ToString(CultureInfo.InvariantCulture));
        notes.Add("Toplam Miktar: " + string.Join("; ", d.Lines.GroupBy(l => l.Unit.Trim().ToUpper(Tr))
            .Select(g => g.Sum(l => l.Quantity).ToString("#,##0.###", Tr) + " " + g.Key)));
        return notes;
    }

    private static string UnitCode(string unit)
    {
        try { return UnitCodes.For(unit); }
        catch (InvalidOperationException) { return "C62"; }   // tanımsız birim: adet kodu
    }

    public static (string First, string Last) SplitName(string full)
    {
        var parts = full.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length < 2 ? (full, ".") : (string.Join(" ", parts[..^1]), parts[^1]);
    }

    private static string Date(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
    private static string Number(decimal v) => v.ToString("0.###", CultureInfo.InvariantCulture);
    private static XElement B(string name, string value) => new(Cbc + name, value);
    private static XElement A(string name, params object[] content) => new(Cac + name, content);

    // ---------- okuma ----------

    /// <summary>XML dış varlık yüklemez (XXE). Geçerli bir DespatchAdvice değilse <see cref="InvalidOperationException"/>.</summary>
    public static ParsedDespatch Parse(string xml)
    {
        XDocument doc;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml.TrimStart('﻿')), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            doc = XDocument.Load(reader);
        }
        catch (XmlException) { throw new InvalidOperationException("Geçerli bir e-İrsaliye (DespatchAdvice) XML'i değil."); }
        var root = doc.Root;
        if (root is null || root.Name.LocalName != "DespatchAdvice")
            throw new InvalidOperationException("Geçerli bir e-İrsaliye (DespatchAdvice) XML'i değil.");

        static string? V(XElement? e) => string.IsNullOrWhiteSpace(e?.Value) ? null : e!.Value.Trim();
        var uuid = V(root.Element(Cbc + "UUID"))?.ToUpperInvariant();
        if (uuid is null || !Guid.TryParse(uuid, out _)) throw new InvalidOperationException("XML'de geçerli bir UUID (ETTN) yok.");
        if (!DateOnly.TryParseExact(V(root.Element(Cbc + "IssueDate")), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var issue))
            throw new InvalidOperationException("XML'de irsaliye tarihi yok ya da okunamadı.");

        (string? Id, string? Name) PartyOf(string holder)
        {
            var p = root.Element(Cac + holder)?.Element(Cac + "Party");
            var person = $"{V(p?.Element(Cac + "Person")?.Element(Cbc + "FirstName"))} {V(p?.Element(Cac + "Person")?.Element(Cbc + "FamilyName"))}".Trim();
            return (V(p?.Element(Cac + "PartyIdentification")?.Element(Cbc + "ID")),
                V(p?.Element(Cac + "PartyName")?.Element(Cbc + "Name")) ?? (person.Length > 0 ? person : null));
        }

        var supplier = PartyOf("DespatchSupplierParty");
        var customer = PartyOf("DeliveryCustomerParty");
        var shipment = root.Element(Cac + "Shipment");
        var driver = shipment?.Descendants(Cac + "DriverPerson").FirstOrDefault();
        var driverName = $"{V(driver?.Element(Cbc + "FirstName"))} {V(driver?.Element(Cbc + "FamilyName"))}".Trim();
        var lines = root.Elements(Cac + "DespatchLine").Select(l =>
        {
            var q = l.Element(Cbc + "DeliveredQuantity");
            var item = l.Element(Cac + "Item");
            return new ParsedDespatchLine(V(item?.Element(Cbc + "Name")), V(item?.Element(Cac + "SellersItemIdentification")?.Element(Cbc + "ID")),
                V(q), q?.Attribute("unitCode")?.Value);
        }).ToList();
        return new ParsedDespatch(V(root.Element(Cbc + "ID")), uuid, issue, supplier.Id, supplier.Name, customer.Id, customer.Name,
            V(shipment?.Descendants(Cbc + "LicensePlateID").FirstOrDefault()), driverName.Length > 0 ? driverName : null, lines);
    }
}
