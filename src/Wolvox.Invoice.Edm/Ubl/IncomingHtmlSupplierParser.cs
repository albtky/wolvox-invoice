using System.Net;
using System.Text.RegularExpressions;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// Gelen e-faturanın EDM'deki HTML görünümünden (PDF ile aynı XSLT çıktısı) satıcı bilgilerini okur. YEDEK kaynaktır: UBL'de boş kalan alanları
/// (vergi dairesi, adres, il, ilçe, telefon, e-posta) tamamlamak için; UBL'deki dolu değer her zaman önceliklidir. Satıcı bloğu gönderene göre
/// değişir (her faturanın kendi şablonu olabilir), bu yüzden etiketler ("Vergi Dairesi:", "Tel:", "E-Posta:") ve "…/ İLÇE / İL" kuyruğu aranır;
/// emin olunamayan alan null bırakılır (yanlış bilgi yazmaktansa boş).
/// </summary>
public static partial class IncomingHtmlSupplierParser
{
    [GeneratedRegex(@"(?is)<(script|style|head)\b.*?</\1>")]
    private static partial Regex Dropped();
    [GeneratedRegex(@"(?i)<\s*(br|/tr|/td|/th|/div|/p|/li|/h\d|/table)\b[^>]*>")]
    private static partial Regex BlockEnd();
    [GeneratedRegex(@"<[^>]+>")]
    private static partial Regex Tags();
    [GeneratedRegex(@"[ \t ]+")]
    private static partial Regex Blanks();
    [GeneratedRegex(@"^(Vergi\s*Dairesi|V\.?\s*D\.?)\s*:\s*(?<v>.+)$", RegexOptions.IgnoreCase)]
    private static partial Regex TaxOfficeLine();
    [GeneratedRegex(@"\bTel(?:efon)?\.?\s*:?\s*(?<v>\+?[\d][\d\s().+-]{5,}?)(?=\s*(?:Fax|Faks|GSM|Cep|Web|E-?\s*Posta|$))", RegexOptions.IgnoreCase)]
    private static partial Regex PhoneLine();
    [GeneratedRegex(@"\bE-?\s*Posta\s*:?\s*(?<v>[^\s@]+@[^\s@]+\.[^\s@]+)", RegexOptions.IgnoreCase)]
    private static partial Regex EmailLine();
    [GeneratedRegex(@"^(Tel|Telefon|Fax|Faks|Web|E-?\s*Posta|Vergi|VKN|TCKN|Mersis|Ticaret|TICARETSICIL|V\.?\s*D)\b", RegexOptions.IgnoreCase)]
    private static partial Regex LabelLine();
    [GeneratedRegex(@"^e-?\s*(Fatura|Ar[sş]iv)\b", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderLine();
    [GeneratedRegex(@"\b(?<zip>\d{5})\b")]
    private static partial Regex Zip();

    public static IncomingSupplier? Parse(string html)
    {
        var text = WebUtility.HtmlDecode(Tags().Replace(BlockEnd().Replace(Dropped().Replace(html, ""), "\n"), " "));
        var lines = text.Split('\n').Select(l => Blanks().Replace(l, " ").Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count == 0) return null;

        string? taxOffice = null, phone = null, email = null;
        foreach (var l in lines.Take(40))
        {
            if (taxOffice is null && TaxOfficeLine().Match(l) is { Success: true } t) taxOffice = Cut(t.Groups["v"].Value, 250);
            if (phone is null && PhoneLine().Match(l) is { Success: true } p) phone = p.Groups["v"].Value.Trim();
            if (email is null && EmailLine().Match(l) is { Success: true } m) email = m.Groups["v"].Value.Trim().TrimEnd('.', ',', ';');
        }

        // Adres bloğu: ünvan satırından sonra, ilk etiket satırına kadar (başlık "e-Fatura" ve JSON benzeri satırlar atlanır)
        var first = lines.FindIndex(l => LabelLine().IsMatch(l));
        var nameIdx = lines.FindIndex(l => !HeaderLine().IsMatch(l) && !l.StartsWith('{') && !l.StartsWith('"'));
        string? address = null, city = null, district = null;
        if (first > 0 && nameIdx >= 0 && first - nameIdx >= 2)
        {
            var block = string.Join(' ', lines.Skip(nameIdx + 1).Take(first - nameIdx - 1));
            (address, district, city) = SplitAddress(block);
        }
        return taxOffice is null && address is null && city is null && district is null && phone is null && email is null
            ? null : new IncomingSupplier(taxOffice, address, city, district, phone, email);
    }

    /// <summary>UBL'deki dolu alanlar korunur; boş olanlar HTML'den tamamlanır.</summary>
    public static IncomingSupplier? Fill(IncomingSupplier? ubl, IncomingSupplier? html) =>
        html is null ? ubl : ubl is null ? html : new IncomingSupplier(
            ubl.TaxOffice ?? html.TaxOffice, ubl.Address ?? html.Address, ubl.City ?? html.City, ubl.District ?? html.District,
            ubl.Phone ?? html.Phone, ubl.Email ?? html.Email);

    /// <summary>UBL'den okunamayan (HTML'den denenecek) alan var mı.</summary>
    public static bool HasGaps(IncomingSupplier? s) =>
        s is null || s.TaxOffice is null || s.Address is null || s.City is null || s.District is null || s.Phone is null || s.Email is null;

    /// <summary>"… 34000 Şişli/ İstanbul" ya da "… KADIKÖY MAH. / İZMİT/ KOCAELİ" → (adres, ilçe, il). Son parça il değilse hiçbiri yazılmaz.</summary>
    private static (string? Address, string? District, string? City) SplitAddress(string block)
    {
        var segments = block.Split('/').Select(s => s.Trim()).Where(s => s.Length > 0).ToList();
        if (segments.Count < 2 || !SupplierAddress.IsProvince(segments[^1]))
            return (Cut(SupplierAddress.Clean(block), 250), null, null);   // il/ilçe ayrıştırılamadı: metin adres olarak kalsın
        var city = segments[^1];
        var districtSeg = segments[^2];
        string? district; string head;
        if (Zip().Matches(districtSeg) is { Count: > 0 } zips && zips[^1] is var z)
        {
            // "… No: 13 34349 Beşiktaş": posta kodundan sonrası ilçe, öncesi adres
            district = SupplierAddress.Clean(districtSeg[(z.Index + z.Length)..]);
            head = districtSeg[..z.Index];
        }
        else
        {
            // posta kodu yok: son sözcük ilçe ("… Cad. No:3 Şişli"), ya da ilçe ayrı parça ("KADIKÖY MAH. / İZMİT / KOCAELİ")
            var words = districtSeg.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            district = words.Length == 0 ? null : words[^1];
            head = string.Join(' ', words.Take(words.Length - 1));
        }
        var rest = segments.Take(segments.Count - 2).Append(head).Where(s => s.Length > 0);
        var address = SupplierAddress.Clean(string.Join(' ', rest));
        return (address.Length == 0 ? null : Cut(address, 250), string.IsNullOrWhiteSpace(district) ? null : district, city);
    }

    private static string Cut(string s, int max) => s.Length > max ? s[..max].TrimEnd() : s;
}
