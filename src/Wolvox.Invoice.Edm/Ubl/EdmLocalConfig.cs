using System.Text.Json;
using System.Xml.Linq;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// Makineye özel e-belge ayarları (git dışı): satıcı (firma) bilgisi config/edm-supplier.local.json,
/// görsel şablonlar config/edm-xslt/{earsiv,efatura}.xslt (KAMU da efatura.xslt: PBE2026000000401 ile 429 aynı),
/// KAMU ödeme hesabı config/edm-kamu.local.json. İlk kez WOLVOX'un gönderdiği bir referans XML'den çıkarılır.
/// </summary>
public static class EdmLocalConfig
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static string SupplierPath(string root) => Path.Combine(root, "config", "edm-supplier.local.json");
    public static string XsltPath(string root, UblProfile profile) =>
        Path.Combine(root, "config", "edm-xslt", profile == UblProfile.EArsivFatura ? "earsiv.xslt" : "efatura.xslt");

    public static UblParty LoadSupplier(string root) =>
        JsonSerializer.Deserialize<UblParty>(File.ReadAllText(SupplierPath(root)), Json)
        ?? throw new InvalidOperationException("edm-supplier.local.json okunamadı.");

    public static byte[] LoadXslt(string root, UblProfile profile) => File.ReadAllBytes(XsltPath(root, profile));

    /// <summary>KAMU faturasındaki firma IBAN'ı. WOLVOX'ta kaynağı bulunamadı (BANKA_HESAP.IBAN_NO boş); gönderilmiş KAMU referansından çıkarılır.</summary>
    public static string KamuAccountPath(string root) => Path.Combine(root, "config", "edm-kamu.local.json");

    /// <summary>Dosya yoksa null (KAMU faturası çağıranda açık hatayla durur).</summary>
    public static UblPayeeAccount? LoadKamuAccount(string root)
    {
        if (!File.Exists(KamuAccountPath(root))) return null;
        var a = JsonSerializer.Deserialize<UblPayeeAccount>(File.ReadAllText(KamuAccountPath(root)), Json)
                ?? throw new InvalidOperationException("edm-kamu.local.json okunamadı.");
        var iban = a.Iban.Replace(" ", "");
        if (!IsValidTrIban(iban)) throw new InvalidOperationException("edm-kamu.local.json: IBAN geçerli bir TR IBAN değil.");
        return a with { Iban = iban };
    }

    /// <summary>TR + 24 hane, ISO 13616 mod 97 kontrolü.</summary>
    public static bool IsValidTrIban(string iban)
    {
        if (iban.Length != 26 || !iban.StartsWith("TR", StringComparison.Ordinal) || !iban.Skip(2).All(char.IsAsciiDigit)) return false;
        var rearranged = iban[4..] + "2927" + iban[2..4];   // T=29, R=27
        var rem = 0;
        foreach (var c in rearranged) rem = (rem * 10 + (c - '0')) % 97;
        return rem == 1;
    }

    /// <summary>Referans UBL'den satıcı bilgisini ve XSLT'yi (KAMU referansında istenirse IBAN'ı) çıkarıp kaydeder. Dönen: yazılan dosyalar.</summary>
    public static List<string> ExtractFrom(XDocument reference, string root, bool writeSupplier, bool writeKamu = false)
    {
        XNamespace cac = UblWriter.Cac, cbc = UblWriter.Cbc;
        var written = new List<string>();
        var profile = reference.Root!.Element(cbc + "ProfileID")?.Value == "EARSIVFATURA" ? UblProfile.EArsivFatura : UblProfile.TemelFatura;

        var bin = reference.Descendants(cbc + "EmbeddedDocumentBinaryObject").FirstOrDefault()
                  ?? throw new InvalidOperationException("Referansta XSLT eki yok.");
        var xsltPath = XsltPath(root, profile);
        Directory.CreateDirectory(Path.GetDirectoryName(xsltPath)!);
        File.WriteAllBytes(xsltPath, Convert.FromBase64String(bin.Value));
        written.Add(xsltPath);

        if (writeSupplier)
        {
            var p = reference.Root!.Element(cac + "AccountingSupplierParty")!.Element(cac + "Party")!;
            string? V(XElement? e) => string.IsNullOrEmpty(e?.Value) ? null : e!.Value;
            var id = p.Element(cac + "PartyIdentification")!.Element(cbc + "ID")!;
            var addr = p.Element(cac + "PostalAddress")!;
            var party = new UblParty(
                id.Attribute("schemeID")!.Value, id.Value,
                V(p.Element(cac + "PartyName")?.Element(cbc + "Name")),
                V(p.Element(cac + "Person")?.Element(cbc + "FirstName")),
                V(p.Element(cac + "Person")?.Element(cbc + "FamilyName")),
                new UblAddress(
                    V(addr.Element(cbc + "StreetName")), V(addr.Element(cbc + "CitySubdivisionName")),
                    V(addr.Element(cbc + "CityName")), V(addr.Element(cac + "Country")?.Element(cbc + "Name")),
                    V(addr.Element(cbc + "Room")), V(addr.Element(cbc + "BlockName")), V(addr.Element(cbc + "BuildingName")),
                    V(addr.Element(cbc + "BuildingNumber")), V(addr.Element(cbc + "PostalZone")), V(addr.Element(cbc + "Region")),
                    V(addr.Element(cbc + "District"))),
                V(p.Element(cac + "PartyTaxScheme")?.Element(cac + "TaxScheme")?.Element(cbc + "Name")),
                V(p.Element(cac + "Contact")?.Element(cbc + "Telephone")),
                V(p.Element(cac + "Contact")?.Element(cbc + "ElectronicMail")),
                V(p.Element(cbc + "WebsiteURI")),
                V(p.Element(cac + "Contact")?.Element(cbc + "Telefax")),
                addr.Element(cbc + "ID") is not null);
            File.WriteAllText(SupplierPath(root), JsonSerializer.Serialize(party, Json));
            written.Add(SupplierPath(root));
        }

        if (writeKamu)
        {
            if (reference.Root!.Element(cbc + "ProfileID")?.Value != "KAMU")
                throw new InvalidOperationException("--kamu için KAMU profilli bir referans gerekir.");
            var acc = reference.Root!.Element(cac + "PaymentMeans")?.Element(cac + "PayeeFinancialAccount")
                      ?? throw new InvalidOperationException("Referansta PaymentMeans/PayeeFinancialAccount yok.");
            var account = new UblPayeeAccount(acc.Element(cbc + "ID")!.Value.Replace(" ", ""), acc.Element(cbc + "CurrencyCode")?.Value ?? "TRY");
            if (!IsValidTrIban(account.Iban)) throw new InvalidOperationException("Referanstaki IBAN geçerli bir TR IBAN değil.");
            File.WriteAllText(KamuAccountPath(root), JsonSerializer.Serialize(account, Json));
            written.Add(KamuAccountPath(root));
        }
        return written;
    }
}
