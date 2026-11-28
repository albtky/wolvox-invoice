using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Customer;

/// <summary>Cari kartının veri eksiği / hatası için bakılan alanlar (hepsi ham WOLVOX değeri).</summary>
public sealed record CustomerQualityInput(string? Name, string? TaxNumber, string? TcNumber, string? TaxOffice, string? Address,
    string? City, string? District, string? Phone, string? Email);

/// <summary>Cari listesi temizlik süzgeçleri. Saf kurallar: veritabanı bağımlılığı yok, hiçbir kartı değiştirmez.</summary>
public static class CustomerQuality
{
    // Vergi / TC numarası durumu (listede tek seçilir)
    public const string NumberNone = "none";
    public const string NumberBad = "bad";
    public const string NumberPlaceholder = "placeholder";   // "bad" içindeki alt küme
    public const string NumberDuplicate = "duplicate";
    public const string NumberValid = "valid";
    public static readonly IReadOnlyList<string> NumberKeys = [NumberNone, NumberBad, NumberPlaceholder, NumberDuplicate, NumberValid];

    // Eksik bilgi (birlikte seçilebilir)
    public const string MissingName = "name";
    public const string MissingOffice = "office";
    public const string MissingAddress = "address";
    public const string MissingCity = "city";
    public const string MissingPhone = "phone";
    public const string MissingEmail = "email";
    public static readonly IReadOnlyList<string> MissingKeys = [MissingName, MissingOffice, MissingAddress, MissingCity, MissingPhone, MissingEmail];

    public const string Placeholder = "11111111111";

    private static bool Blank(string? s) => string.IsNullOrWhiteSpace(s);

    /// <summary>Kartın dolu numaraları (kırpılmış, yinelenmeden).</summary>
    public static IReadOnlyList<string> Numbers(string? taxNumber, string? tcNumber) =>
        new[] { taxNumber, tcNumber }.Where(n => !Blank(n)).Select(n => n!.Trim()).Distinct(StringComparer.Ordinal).ToList();

    private static bool Valid(string number) => TaxIdValidator.IsValidVkn(number) || TaxIdValidator.IsValidTckn(number);

    /// <summary>Birden çok kartta geçen GEÇERLİ numaralar (hatalı ve geçici numaraların ayrı süzgeci var).</summary>
    public static IReadOnlySet<string> SharedNumbers(IEnumerable<(string? TaxNumber, string? TcNumber)> cards) =>
        cards.SelectMany(c => Numbers(c.TaxNumber, c.TcNumber)).Where(Valid)
            .GroupBy(n => n, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet(StringComparer.Ordinal);

    /// <summary>Kartın uyduğu tüm süzgeç anahtarları.</summary>
    public static IReadOnlySet<string> Tags(CustomerQualityInput card, IReadOnlySet<string> shared)
    {
        var tags = new HashSet<string>(StringComparer.Ordinal);
        var numbers = Numbers(card.TaxNumber, card.TcNumber);
        if (numbers.Count == 0) tags.Add(NumberNone);
        else if (numbers.Any(Valid)) tags.Add(NumberValid);
        else
        {
            tags.Add(NumberBad);
            if (numbers.Contains(Placeholder)) tags.Add(NumberPlaceholder);
        }
        if (numbers.Any(shared.Contains)) tags.Add(NumberDuplicate);

        if (Blank(card.Name)) tags.Add(MissingName);
        // Vergi dairesi yalnız 10 haneli vergi numarası olan kartta aranır (şahıs kartında zorunlu değil)
        if (Blank(card.TaxOffice) && numbers.Any(n => n.Length == 10 && n.All(char.IsAsciiDigit))) tags.Add(MissingOffice);
        if (Blank(card.Address)) tags.Add(MissingAddress);
        if (Blank(card.City) || Blank(card.District)) tags.Add(MissingCity);
        if (Blank(card.Phone)) tags.Add(MissingPhone);
        if (Blank(card.Email)) tags.Add(MissingEmail);
        return tags;
    }
}

/// <summary>Seçili süzgeçler. Tanınmayan anahtar yok sayılır.</summary>
public sealed record CustomerFilter(string? Number, IReadOnlyList<string> Missing)
{
    public static CustomerFilter Parse(string? number, string? missing) => new(
        CustomerQuality.NumberKeys.FirstOrDefault(k => k == number?.Trim()),
        (missing ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(CustomerQuality.MissingKeys.Contains).Distinct(StringComparer.Ordinal).ToList());

    public bool IsEmpty => Number is null && Missing.Count == 0;

    public bool Matches(IReadOnlySet<string> tags) => (Number is null || tags.Contains(Number)) && Missing.All(tags.Contains);
}
