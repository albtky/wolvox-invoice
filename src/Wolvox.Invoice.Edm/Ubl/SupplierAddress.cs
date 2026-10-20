using System.Globalization;
using System.Text.RegularExpressions;

namespace Wolvox.Invoice.Edm.Ubl;

/// <summary>
/// Gelen e-faturadaki satıcı adresini il / ilçe / mahalle olarak ayırır. Gönderenler UBL alanlarını tutarsız doldurur
/// (gerçek örnek: <c>CitySubdivisionName = "KADIKÖY MAH. / İZMİT"</c>, <c>CityName = "KOCAELİ"</c>); PDF'de insan okuyacağı biçimde
/// "KADIKÖY MAH. / İZMİT / KOCAELİ" görünür. Cari formuna ilçe olarak "KADIKÖY MAH. / İZMİT" gitmesin diye mahalle adrese, ilçe ilçeye yazılır.
/// </summary>
public static partial class SupplierAddress
{
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    // 81 il (aranırken Türkçe harf/nokta farkı yok sayılır); ek: AFYON, İÇEL
    private static readonly HashSet<string> Provinces = new(StringComparer.Ordinal)
    {
        "ADANA","ADIYAMAN","AFYONKARAHISAR","AFYON","AGRI","AKSARAY","AMASYA","ANKARA","ANTALYA","ARDAHAN","ARTVIN","AYDIN","BALIKESIR","BARTIN","BATMAN",
        "BAYBURT","BILECIK","BINGOL","BITLIS","BOLU","BURDUR","BURSA","CANAKKALE","CANKIRI","CORUM","DENIZLI","DIYARBAKIR","DUZCE","EDIRNE","ELAZIG",
        "ERZINCAN","ERZURUM","ESKISEHIR","GAZIANTEP","GIRESUN","GUMUSHANE","HAKKARI","HATAY","IGDIR","ISPARTA","ISTANBUL","IZMIR","KAHRAMANMARAS","KARABUK",
        "KARAMAN","KARS","KASTAMONU","KAYSERI","KILIS","KIRIKKALE","KIRKLARELI","KIRSEHIR","KOCAELI","KONYA","KUTAHYA","MALATYA","MANISA","MARDIN","MERSIN",
        "ICEL","MUGLA","MUS","NEVSEHIR","NIGDE","ORDU","OSMANIYE","RIZE","SAKARYA","SAMSUN","SANLIURFA","SIIRT","SINOP","SIVAS","SIRNAK","TEKIRDAG","TOKAT",
        "TRABZON","TUNCELI","USAK","VAN","YALOVA","YOZGAT","ZONGULDAK",
    };

    [GeneratedRegex(@"\b(MAH|MAHALLE|MAHALLESI|MH|KOY|KOYU)\b", RegexOptions.CultureInvariant)]
    private static partial Regex MahalleWord();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    public static string Clean(string? s) => Spaces().Replace(s ?? "", " ").Trim().Trim('/').Trim();

    /// <summary>Büyük harf, Türkçe harfler ASCII'ye, noktalama atılır: "KADIKÖY MAH." → "KADIKOY MAH".</summary>
    public static string Fold(string? s)
    {
        var u = (s ?? "").ToUpper(Tr);
        var sb = new System.Text.StringBuilder(u.Length);
        foreach (var c in u)
            sb.Append(c switch { 'Ç' => 'C', 'Ğ' => 'G', 'İ' => 'I', 'Ö' => 'O', 'Ş' => 'S', 'Ü' => 'U', 'Â' => 'A', 'Î' => 'I', 'Û' => 'U', _ => c });
        return Spaces().Replace(Regex.Replace(sb.ToString(), @"[.,;:()]", " "), " ").Trim();
    }

    public static bool IsProvince(string? s) => Provinces.Contains(Fold(s));
    public static bool IsMahalle(string? s) => MahalleWord().IsMatch(Fold(s));

    /// <summary>
    /// <paramref name="subdivision"/> (CitySubdivisionName) ve <paramref name="city"/> (CityName) alanlarını ayırır:
    /// "MAH / İLÇE" → mahalle + ilçe; yalnız "…MAH." → mahalle (ilçe bilinmez); "İLÇE/ İL" biçimindeki il alanı bölünür;
    /// il alanında ilçe, ilçe alanında il varsa yer değiştirir.
    /// </summary>
    public static (string? Mahalle, string? District, string? City) Split(string? subdivision, string? city)
    {
        string? mahalle = null, district = null, cityOut = Clean(city);
        var parts = (subdivision ?? "").Split('/').Select(Clean).Where(p => p.Length > 0).ToList();
        if (parts.Count > 0)
        {
            district = parts[^1];
            if (parts.Count > 1) mahalle = string.Join(' ', parts[..^1]);
            if (IsMahalle(district)) { mahalle = mahalle is null ? district : mahalle + " " + district; district = null; }
        }
        if (cityOut.Contains('/'))
        {
            var cp = cityOut.Split('/').Select(Clean).Where(p => p.Length > 0).ToList();
            cityOut = cp[^1];
            if (cp.Count > 1 && district is null) district = cp[^2];
        }
        if (cityOut.Length > 0 && !IsProvince(cityOut) && IsProvince(district)) (cityOut, district) = (district!, cityOut);   // il/ilçe ters yazılmış
        return (mahalle, district, cityOut.Length == 0 ? null : cityOut);
    }
}
