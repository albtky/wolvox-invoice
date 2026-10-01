using System.Globalization;
using System.Text;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// WOLVOX'un YAZI_ILE notu: üçlü grup + ölçek tek kelime, her grup büyük harfle, gruplar boşluksuz.
/// Referanslar: 120 "Yüzyirmi . ₺", 1100 "BinYüz . ₺", 2448 "İkibinDörtyüzkırksekiz . ₺",
/// 10512 "OnbinBeşyüzoniki . ₺", 118,80 "Yüzonsekiz . ₺ Seksen . Kr".
/// </summary>
public static class TurkishAmountInWords
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");
    private static readonly string[] Ones = { "", "bir", "iki", "üç", "dört", "beş", "altı", "yedi", "sekiz", "dokuz" };
    private static readonly string[] Tens = { "", "on", "yirmi", "otuz", "kırk", "elli", "altmış", "yetmiş", "seksen", "doksan" };
    private static readonly string[] Scales = { "", "bin", "milyon", "milyar", "trilyon" };

    public static string Format(decimal amount)
    {
        if (amount < 0) throw new ArgumentOutOfRangeException(nameof(amount));
        var rounded = Math.Round(amount, 2, MidpointRounding.AwayFromZero);
        var lira = (long)decimal.Truncate(rounded);
        var kurus = (int)((rounded - lira) * 100);
        var s = $"{Words(lira)} . ₺";
        return kurus > 0 ? $"{s} {Words(kurus)} . Kr" : s;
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
