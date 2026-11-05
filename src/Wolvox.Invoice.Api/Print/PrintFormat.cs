using System.Globalization;
using System.Text;

namespace Wolvox.Invoice.Api.Print;

/// <summary>
/// Belge çıktısı biçimleri: Türkçe sayı (1.234,56), tarih (gg.aa.yyyy), para birimi ve güvenli dosya adı. Kültür verisine (ICU / NLS) bağlı değildir:
/// sabit <see cref="NumberFormatInfo"/> kullanır, böylece her sunucuda aynı çıktıyı verir.
/// </summary>
public static class PrintFormat
{
    private static readonly NumberFormatInfo Tr = new()
    {
        NumberDecimalSeparator = ",", NumberGroupSeparator = ".", NumberGroupSizes = [3], NegativeSign = "-",
    };

    /// <summary>1.234,56</summary>
    public static string Money(decimal v) => v.ToString("#,##0.00", Tr);

    /// <summary>Miktar: gereksiz ondalık yok (1.250 · 12,5 · 0,125).</summary>
    public static string Qty(decimal v) => v.ToString("#,##0.####", Tr);

    /// <summary>Birim fiyat: en az 2, en çok 4 ondalık (12,50 · 12,3456).</summary>
    public static string Price(decimal v) => v.ToString("#,##0.00##", Tr);

    /// <summary>%20 · %7,5</summary>
    public static string Percent(decimal v) => "%" + v.ToString("0.##", Tr);

    public static string Date(DateOnly d) => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    public static string Symbol(string currency) => currency == "USD" ? "$" : "₺";

    public static string CurrencyName(string currency) => currency == "USD" ? "Amerikan Doları ($)" : "Türk Lirası (₺)";

    private static readonly Dictionary<char, char> TurkishFold = new()
    {
        ['ç'] = 'c', ['Ç'] = 'C', ['ğ'] = 'g', ['Ğ'] = 'G', ['ı'] = 'i', ['İ'] = 'I', ['ö'] = 'o', ['Ö'] = 'O', ['ş'] = 's', ['Ş'] = 'S', ['ü'] = 'u', ['Ü'] = 'U',
    };

    /// <summary>Türkçe harfleri ASCII'ye çevirir, diğer aksanları atar; yalnızca harf / rakam / tire / alt çizgi kalır, boşluk → alt çizgi, tekrarlar tek.</summary>
    public static string SafePart(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var sb = new StringBuilder();
        foreach (var raw in text.Trim().Normalize(NormalizationForm.FormC))
        {
            var c = TurkishFold.TryGetValue(raw, out var f) ? f : raw;
            if (c < 128) { sb.Append(char.IsAsciiLetterOrDigit(c) || c == '-' ? c : '_'); continue; }
            // diğer Latin aksanları (é → e): ayrıştırıp temel harfi al
            foreach (var d in c.ToString().Normalize(NormalizationForm.FormD))
                if (d < 128 && char.IsAsciiLetterOrDigit(d)) sb.Append(d);
        }
        var s = System.Text.RegularExpressions.Regex.Replace(sb.ToString(), "_{2,}", "_").Trim('_');
        return s.Length > maxLength ? s[..maxLength].TrimEnd('_') : s;
    }

    /// <summary><c>Teklif_TKL-2026-0001_ACME_LTD.pdf</c> / <c>Siparis_SIP-2026-0001_ACME_LTD.pdf</c> (güvenli, ASCII).</summary>
    public static string FileName(DocumentPrintKind kind, string number, string? customerName)
    {
        var prefix = kind == DocumentPrintKind.Quote ? "Teklif" : "Siparis";
        var no = SafePart(number, 40);
        var customer = SafePart(customerName, 40);
        return string.Join('_', new[] { prefix, no, customer }.Where(p => p.Length > 0)) + ".pdf";
    }
}
