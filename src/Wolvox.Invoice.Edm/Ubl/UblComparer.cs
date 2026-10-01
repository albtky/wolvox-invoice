using System.Xml.Linq;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// İki UBL'i yaprak düğüm (değer + nitelikler) bazında karşılaştırır.
/// Yok sayılanlar: imza (ext:UBLExtensions içeriği, cac:Signature), XSLT içeriği ve kimliği/tarihi (gönderim anında üretilir).
/// Boş eleman ile eksik eleman ayrı raporlanır.
/// </summary>
public static class UblComparer
{
    public sealed record Diff(string Path, string? Expected, string? Actual);

    public static List<Diff> Compare(XDocument expected, XDocument actual)
    {
        var e = Flatten(expected); var a = Flatten(actual);
        var diffs = new List<Diff>();
        foreach (var key in e.Keys.Union(a.Keys).OrderBy(k => k, StringComparer.Ordinal))
        {
            e.TryGetValue(key, out var ev); a.TryGetValue(key, out var av);
            if (ev != av) diffs.Add(new Diff(key, ev, av));
        }
        return diffs;
    }

    private static Dictionary<string, string> Flatten(XDocument doc)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        Walk(doc.Root!, "", result);
        return result;
    }

    private static void Walk(XElement el, string parent, Dictionary<string, string> result)
    {
        var name = el.Name.LocalName;
        if (name is "UBLExtensions" or "Signature") return;
        var siblings = el.Parent?.Elements(el.Name).ToList();
        var idx = siblings is { Count: > 1 } ? $"[{siblings.IndexOf(el) + 1}]" : "";
        var path = $"{parent}/{name}{idx}";

        // XSLT eki: içerik, kimlik ve tarih karşılaştırılmaz (yalnızca varlığı)
        if (name == "AdditionalDocumentReference" && el.Elements().Any(c => c.Name.LocalName == "DocumentType" && c.Value == "XSLT"))
        {
            result[$"{path}/DocumentType"] = "XSLT";
            return;
        }

        foreach (var at in el.Attributes().Where(a => !a.IsNamespaceDeclaration && a.Name.LocalName != "schemaLocation"))
            result[$"{path}/@{at.Name.LocalName}"] = at.Value;
        if (!el.HasElements) { result[path] = el.Value; return; }
        foreach (var c in el.Elements()) Walk(c, path, result);
    }
}
