using System.Globalization;
using System.Text;

namespace Wolvox.Invoice.Core.Text;

/// <summary>
/// Web arayüzü araması: Türkçe büyük/küçük harf ve aksan duyarsız ("şeker" = "SEKER", "istanbul" = "İSTANBUL" = "ISTANBUL").
/// Yalnızca aday listesi üretir; seçimi kullanıcı yapar (otomatik isim eşleştirmesi yok).
/// </summary>
public static class TurkishSearch
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static string Normalize(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var upper = s.ToUpper(Tr);
        var sb = new StringBuilder(upper.Length);
        var space = false;
        foreach (var c in upper)
        {
            var m = c switch
            {
                'İ' or 'I' or 'Î' => 'I', 'Ş' => 'S', 'Ğ' => 'G', 'Ü' or 'Û' => 'U', 'Ö' => 'O', 'Ç' => 'C', 'Â' => 'A',
                _ => c,
            };
            if (char.IsLetterOrDigit(m)) { sb.Append(m); space = false; }
            else if (!space && sb.Length > 0) { sb.Append(' '); space = true; }
        }
        return sb.ToString().TrimEnd();
    }

    public static string[] Tokens(string? query) =>
        Normalize(query).Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>
    /// Ad puanı: tüm sözcükler adda geçmiyorsa 0. Tam eşitlik &gt; baştan başlama &gt; sözcük başı &gt; içerme; kısa ad önde.
    /// </summary>
    public static int NameScore(string[] tokens, string normalizedName)
    {
        if (tokens.Length == 0 || normalizedName.Length == 0) return 0;
        var score = 100;
        foreach (var t in tokens)
        {
            var i = normalizedName.IndexOf(t, StringComparison.Ordinal);
            if (i < 0) return 0;
            if (i == 0 || normalizedName[i - 1] == ' ') score += 10;
        }
        var joined = string.Join(' ', tokens);
        if (normalizedName == joined) score += 500;
        else if (normalizedName.StartsWith(joined, StringComparison.Ordinal)) score += 50;
        return score - Math.Min(normalizedName.Length / 10, 40);
    }

    /// <summary>Kod / VKN / barkod gibi tekil alanlarda tam eşleşme (boşluk ve harf duyarsız).</summary>
    public static bool ExactKey(string query, string? key) =>
        !string.IsNullOrWhiteSpace(key) && Normalize(query).Replace(" ", "") == Normalize(key).Replace(" ", "");

    // ---- "Bunu mu demek istediniz?" (yalnızca kesin arama boş kalınca; sonuçlar öneri, otomatik seçilmez) ----

    /// <summary>Şirket türü ve bağlaç kelimeleri: aranan kelimede zorunlu tutulmaz ("ABC Yapı Limited" → "ABC YAPI … LTD. ŞTİ.").</summary>
    private static readonly HashSet<string> SuffixWords = new(StringComparer.Ordinal)
    {
        "LTD", "LIMITED", "STI", "SIRKETI", "SIRKET", "AS", "A", "S", "ANONIM", "TIC", "TICARET", "SAN", "SANAYI", "VE", "VS",
        "INS", "INSAAT", "PAZ", "PAZARLAMA", "LTDSTI", "FIRMASI", "FIRMA", "SUBESI",
    };

    public const double SuggestionThreshold = 0.6;
    private const double TokenMatch = 0.75;

    /// <summary>
    /// Benzerlik puanı 0–1: aranan her kelime için adın en benzer kelimesi (içerme/önek 1, ortak kök ≥ %80 0.85, yoksa
    /// 1 − Levenshtein/uzunluk); ortalama alınır. En az bir kelime güçlü eşleşmeli. Şirket ekleri aranan kelimelerden çıkarılır.
    /// </summary>
    public static double SimilarityScore(string[] queryTokens, string normalizedName)
    {
        var q = queryTokens.Where(t => !SuffixWords.Contains(t)).ToArray();
        if (q.Length == 0) q = queryTokens;
        var name = normalizedName.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (q.Length == 0 || name.Length == 0) return 0;
        double sum = 0;
        var strong = 0;
        foreach (var t in q)
        {
            var best = 0d;
            foreach (var n in name) best = Math.Max(best, TokenSimilarity(t, n));
            sum += best;
            if (best >= TokenMatch) strong++;
        }
        return strong == 0 ? 0 : sum / q.Length;
    }

    public static double TokenSimilarity(string a, string b)
    {
        if (a == b) return 1;
        if (a.Length >= 2 && b.Length >= 2 && (b.StartsWith(a, StringComparison.Ordinal) || a.StartsWith(b, StringComparison.Ordinal))) return 1;
        var common = 0;
        while (common < Math.Min(a.Length, b.Length) && a[common] == b[common]) common++;
        if (common >= 4 && common >= 0.8 * Math.Min(a.Length, b.Length)) return 0.85;   // Türkçe ek/ses değişimi: KAGIDI ↔ KAGIT
        var max = Math.Max(a.Length, b.Length);
        return max < 3 ? 0 : 1 - (double)Levenshtein(a, b) / max;
    }

    public static int Levenshtein(string a, string b)
    {
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (var j = 0; j <= b.Length; j++) prev[j] = j;
        for (var i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (var j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }
}
