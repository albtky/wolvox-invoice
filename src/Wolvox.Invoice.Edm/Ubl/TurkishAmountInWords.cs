using System.Globalization;
using System.Text;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// WOLVOX'un YAZI_ILE notu: üçlü grup + ölçek tek kelime, her grup büyük harfle, gruplar boşluksuz.
/// Kuruş/sent YUVARLANMAZ, KESİLİR (2026-10-03): 965125,3056 ₺ → "… . ₺ Otuz . Kr" (PBB2026000000022),
/// 70000,0999 → "Dokuz", 1409,898 → "Seksendokuz"; USD 3540,2496 → "… . USD Yirmidört . $" (PBE2026000000423).
/// TL: "Yüzonsekiz . ₺ Seksen . Kr"; USD: "ÜçbinBeşyüzkırk . USD Yirmidört . $", kuruşsuz "BinYüzyetmişaltı . USD".
/// </summary>
public static class TurkishAmountInWords
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly string[] Ones = { "", "bir", "iki", "üç", "dört", "beş", "altı", "yedi", "sekiz", "dokuz" };
    private static readonly string[] Tens = { "", "on", "yirmi", "otuz", "kırk", "elli", "altmış", "yetmiş", "seksen", "doksan" };
    private static readonly string[] Scales = { "", "bin", "milyon", "milyar", "trilyon" };

    /// <param name="amount">Yuvarlanmamış tutar (FATURA.TOPLAM_GENEL_KPB / _DVZ)</param>
    /// <param name="currency">TRY | USD (diğerleri doğrulanmadı)</param>
    public static string Format(decimal amount, string currency = "TRY")
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        var (main, sub) = currency switch
        {
            "TRY" => ("₺", "Kr"),
            "USD" => ("USD", "$"),
            _ => throw new NotSupportedException($"YAZI_ILE: {currency} para birimi doğrulanmadı."),
        };
        var whole = (long)decimal.Truncate(amount);
        var cents = (int)decimal.Truncate((amount - whole) * 100);
        var s = $"{Words(whole)} . {main}";
        return cents > 0 ? $"{s} {Words(cents)} . {sub}" : s;
    }

    public static string Words(long n)
    {
        if (n == 0) return "Sıfır";
        var groups = new List<string>();
        for (var scale = 0; n > 0; scale++, n /= 1000)
        {
            var g = (int)(n % 1000);
            if (g == 0) continue;
            var w = scale == 1 && g == 1 ? "" : Group(g);   // "bin", "birbin" değil
            groups.Insert(0, Capitalize(w + Scales[scale]));
        }
        return string.Concat(groups);
    }

    private static string Group(int g)
    {
        var sb = new StringBuilder();
        var h = g / 100;
        if (h > 0) sb.Append(h == 1 ? "yüz" : Ones[h] + "yüz");
        sb.Append(Tens[g / 10 % 10]).Append(Ones[g % 10]);
        return sb.ToString();
    }

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpper(s[0], Tr) + s[1..];
}
