using System.Globalization;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// WOLVOX birim adı → UBL-TR birim kodu (UN/ECE Rec 20, GİB UBL-TR Kod Listeleri).
/// Referanslarda doğrulanan: ADET → C62. Diğerleri kod listesinden; tanımsız birim reddedilir (uydurma yok).
/// </summary>
public static class UnitCodes
{
    private static readonly Dictionary<string, string> Map = new(StringComparer.Ordinal)
    {
        ["ADET"] = "C62", ["AD"] = "C62",
        ["KG"] = "KGM", ["GR"] = "GRM", ["TON"] = "TNE",
        ["LT"] = "LTR", ["LITRE"] = "LTR",
        ["MT"] = "MTR", ["M"] = "MTR", ["METRE"] = "MTR", ["M2"] = "MTK", ["M3"] = "MTQ",
        ["PAKET"] = "PA", ["KUTU"] = "BX", ["KOLI"] = "CT", ["TAKIM"] = "SET",
        ["SAAT"] = "HUR", ["GUN"] = "DAY", ["AY"] = "MON", ["YIL"] = "ANN",
    };

    public static string For(string? unit)
    {
        // Birimi boş satır: WOLVOX C62 gönderiyor (PBB2026000000022 14 satır, PBE2026000000339)
        if (string.IsNullOrWhiteSpace(unit)) return "C62";
        var key = unit.Trim().ToUpper(CultureInfo.GetCultureInfo("tr-TR"))
            .Replace('Ü', 'U').Replace('İ', 'I').Replace('Ş', 'S').Replace('Ğ', 'G').Replace('Ç', 'C').Replace('Ö', 'O');
        return Map.TryGetValue(key, out var code) ? code
            : throw new InvalidOperationException($"Birim '{unit}' için UBL-TR birim kodu tanımlı değil (Ubl/UnitCodes.cs).");
    }
}
