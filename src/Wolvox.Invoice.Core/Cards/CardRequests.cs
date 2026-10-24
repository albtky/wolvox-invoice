using System.Globalization;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Cards;

/// <summary>Kolay Fatura "Cari ekle" formu: WOLVOX'ta yeni cari kartı (kod WOLVOX cari sayacından).</summary>
public sealed class CustomerCardRequest
{
    /// <summary>Firma ünvanı (şahısta ad soyad).</summary>
    public string Name { get; set; } = "";

    /// <summary>VKN (10 hane) ya da şahıs için TCKN (11 hane).</summary>
    public string TaxNumber { get; set; } = "";
    public string? TaxOffice { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }

    /// <summary>e-belge türü: "e-Fatura" / "e-Arşiv"; boşsa GİB listesine göre (EFATURA_FIRMA).</summary>
    public string? EInvoice { get; set; }
}

/// <summary>Kolay Fatura "Stok ekle" formu: WOLVOX'ta yeni stok kartı (kod WOLVOX stok sayacından).</summary>
public sealed class StockCardRequest
{
    public string Name { get; set; } = "";
    public string? Barcode { get; set; }

    /// <summary>Satış fiyatı (WOLVOX "SATIŞ FİYATI -1"); boşsa fiyat satırı yazılmaz.</summary>
    public decimal? Price { get; set; }

    /// <summary>Fiyatın para birimi: TRY / USD.</summary>
    public string PriceCurrency { get; set; } = "USD";

    /// <summary>Girilen fiyat KDV dahil mi (WOLVOX'a KDV hariç yazılır).</summary>
    public bool PriceIncludesVat { get; set; }
    public decimal VatRate { get; set; } = 20m;

    /// <summary>Aynı adda stok varken yine de eklensin (kullanıcı önizlemede gördü).</summary>
    public bool AllowDuplicateName { get; set; }

    /// <summary>WOLVOX "Web'de görünsün" kutusu (STOK.WEBDE_GORUNSUN = 1).</summary>
    public bool WebVisible { get; set; }

    /// <summary>İsteğe bağlı kart resmi (base64; JPEG ya da PNG). Sunucudaki resim klasörüne kaydedilir, yolu STOK.RESIM_YOLU'na yazılır.</summary>
    public string? ImageBase64 { get; set; }
}

/// <summary>Doğrulanmış ve WOLVOX biçimine getirilmiş cari kartı.</summary>
public sealed record NormalizedCustomerCard(
    string Name, string? TaxNumber, string? TcNumber, string? FirstName, string? LastName,
    string TaxOffice, string Address, string City, string District, string? Phone, string? Email, int? EInvoiceUsage);

/// <summary>Doğrulanmış stok kartı. Fiyat KDV hariç, para biriminde (TL 4, $ 3 hane — WOLVOX fiyat hassasiyeti).</summary>
public sealed record NormalizedStockCard(string Name, string? Barcode, decimal? PriceExclVat, string PriceCurrency, decimal VatRate,
    bool WebVisible = false, byte[]? ImageBytes = null, string? ImageExtension = null);

/// <summary>
/// Kart formlarının doğrulaması ve WOLVOX biçimi (referans kartlar: CARI 7195/7196/7197, STOK 12006/12007/11841):
/// il, ilçe ve vergi dairesi Türkçe büyük harf; telefon yalnızca rakam, ülke kodu ve baştaki 0 olmadan (TEST_CARI '2623333333').
/// Alan uzunlukları WOLVOX şemasından (CARI.TICARI_UNVANI 250, ADI/SOYADI 50, ILI_1/ILCESI_1 25, TEL1 20, E_MAIL 60; STOK.STOK_ADI 250, BARKODU 100).
/// </summary>
public static partial class CardValidator
{
    public const int NameMax = 250, TaxOfficeMax = 250, AddressMax = 250, CityMax = 25, PhoneMax = 20, EmailMax = 60;
    public const int StockNameMax = 250, BarcodeMax = 100, PersonNameMax = 50;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    [GeneratedRegex(@"^[^@\s;,<>]+@[^@\s;,<>]+\.[^@\s;,<>]{2,}$", RegexOptions.CultureInvariant)]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    /// <summary>Boşlukları teke indirir, satır sonlarını boşluğa çevirir.</summary>
    public static string Clean(string? s) => Spaces().Replace(s ?? "", " ").Trim();

    public static string Upper(string? s) => Clean(s).ToUpper(Tr);

    /// <summary>Telefon: yalnızca rakam; +90 / 0090 / baştaki 0 atılır (WOLVOX kartlarındaki biçim). Boşsa null.</summary>
    public static string? Phone(string? raw)
    {
        var d = new string((raw ?? "").Where(char.IsAsciiDigit).ToArray());
        if (d.StartsWith("00", StringComparison.Ordinal)) d = d[2..];
        if (d.Length == 12 && d.StartsWith("90", StringComparison.Ordinal)) d = d[2..];
        if (d.Length == 11 && d[0] == '0') d = d[1..];
        return d.Length == 0 ? null : d;
    }

    /// <summary>
    /// Cari formuna önerilecek telefon: normalleştirilir (+90/baştaki 0 atılır); ekranda "0" + 10 hane. 7-9 haneli (alan kodu eksik) numara da yazılır:
    /// kullanıcı formda alan kodunu ekler (form 10 hane ister). 7 haneden kısa ya da 20'den uzunsa null.
    /// </summary>
    public static string? PhoneOrNull(string? raw) =>
        Phone(raw) is { Length: >= 7 and <= PhoneMax } p ? (p.Length == 10 ? "0" + p : p) : null;

    /// <summary>
    /// Cari formuna önerilecek e-posta: küçük harf, en fazla 60 karakter ve biçimi geçerli olmalı. Birden çok adres varsa (; , ya da boşlukla)
    /// ilk geçerli olan alınır; yoksa null (form geçersiz kalmasın).
    /// </summary>
    public static string? EmailOrNull(string? raw) =>
        Clean(raw).ToLowerInvariant().Split(new[] { ';', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .FirstOrDefault(e => e.Length <= EmailMax && EmailPattern().IsMatch(e));

    public static (NormalizedCustomerCard? Card, List<string> Errors) Customer(CustomerCardRequest r)
    {
        var errors = new List<string>();
        var name = Clean(r.Name);
        var tax = new string((r.TaxNumber ?? "").Where(c => !char.IsWhiteSpace(c)).ToArray());
        string? vkn = null, tckn = null, first = null, last = null;
        if (name.Length == 0) errors.Add("Firma ünvanı gerekli.");
        else if (name.Length > NameMax) errors.Add($"Firma ünvanı en fazla {NameMax} karakter olabilir.");
        if (tax.Length == 10)
        {
            if (TaxIdValidator.IsValidVkn(tax)) vkn = tax;
            else errors.Add("Vergi numarası geçersiz (10 haneli VKN kontrol hanesi tutmuyor).");
        }
        else if (tax.Length == 11)
        {
            if (TaxIdValidator.IsValidTckn(tax)) tckn = tax;
            else errors.Add("TC kimlik numarası geçersiz.");
            // Şahıs carisi (TEST_CARI): ADI + SOYADI + TICARI_UNVANI; soyadı son kelime
            var parts = name.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) errors.Add("TC kimlik numaralı caride ad ve soyad birlikte yazılmalı.");
            else
            {
                first = string.Join(' ', parts[..^1]);
                last = parts[^1];
                if (first.Length > PersonNameMax || last.Length > PersonNameMax) errors.Add($"Ad ve soyad en fazla {PersonNameMax} karakter olabilir.");
            }
        }
        else errors.Add("Vergi numarası 10 hane (VKN) ya da 11 hane (TCKN) olmalı.");

        var office = Upper(r.TaxOffice);
        if (office.Length == 0) errors.Add("Vergi dairesi gerekli.");
        else if (office.Length > TaxOfficeMax) errors.Add($"Vergi dairesi en fazla {TaxOfficeMax} karakter olabilir.");
        var address = Clean(r.Address);
        if (address.Length == 0) errors.Add("Adres gerekli.");
        else if (address.Length > AddressMax) errors.Add($"Adres en fazla {AddressMax} karakter olabilir.");
        // e-belgede alıcı adresi il/ilçe ister (UBL CityName / CitySubdivisionName cari kartından)
        var city = Upper(r.City);
        var district = Upper(r.District);
        if (city.Length == 0) errors.Add("İl gerekli.");
        else if (city.Length > CityMax) errors.Add($"İl en fazla {CityMax} karakter olabilir.");
        if (district.Length == 0) errors.Add("İlçe gerekli.");
        else if (district.Length > CityMax) errors.Add($"İlçe en fazla {CityMax} karakter olabilir.");

        var phone = Phone(r.Phone);
        if (phone is not null && (phone.Length < 10 || phone.Length > PhoneMax)) errors.Add("Telefon numarası geçersiz (alan koduyla 10 hane).");
        var email = Clean(r.Email).ToLowerInvariant();
        if (email.Length > 0 && (email.Length > EmailMax || !EmailPattern().IsMatch(email))) errors.Add("E-posta adresi geçersiz.");

        int? usage = Clean(r.EInvoice) switch
        {
            "" => null,
            "e-Fatura" => 1,
            "e-Arşiv" => 2,
            _ => -1,
        };
        if (usage == -1) { errors.Add("e-belge türü e-Fatura ya da e-Arşiv olmalı."); usage = null; }

        if (errors.Count > 0) return (null, errors);
        return (new NormalizedCustomerCard(name, vkn, tckn, first, last, office, address, city, district, phone,
            email.Length == 0 ? null : email, usage), errors);
    }

    /// <summary>TL fiyat 4 hane, dolar fiyat 3 hane (AYAR.STOK_FIYAT_HASSASIYETI; web fatura ekranıyla aynı).</summary>
    public static int PricePrecision(string currency) => currency == "USD" ? 3 : 4;

    public const int ImageMaxBytes = 3 * 1024 * 1024;

    /// <summary>Resim: base64 çözülür, boyut ≤ 3 MB, içerik JPEG ya da PNG imzasıyla doğrulanır (uzantı içerikten, istemci adından değil).</summary>
    public static (byte[]? Bytes, string? Extension, string? Error) DecodeImage(string base64)
    {
        var s = base64.Trim();
        if (s.StartsWith("data:", StringComparison.OrdinalIgnoreCase))   // "data:image/jpeg;base64,...." biçimi de kabul edilir
        {
            var comma = s.IndexOf(',', StringComparison.Ordinal);
            if (comma > 0) s = s[(comma + 1)..];
        }
        byte[] bytes;
        try { bytes = Convert.FromBase64String(s); }
        catch (FormatException) { return (null, null, "Resim okunamadı (geçersiz veri)."); }
        if (bytes.Length == 0) return (null, null, "Resim boş.");
        if (bytes.Length > ImageMaxBytes) return (null, null, "Resim en fazla 3 MB olabilir.");
        if (bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF) return (bytes, "jpg", null);
        if (bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47) return (bytes, "png", null);
        return (null, null, "Resim JPEG ya da PNG olmalı.");
    }

    public static (NormalizedStockCard? Card, List<string> Errors) Stock(StockCardRequest r, IReadOnlySet<decimal> allowedVatRates)
    {
        var errors = new List<string>();
        var name = Clean(r.Name);
        if (name.Length == 0) errors.Add("Ürün adı gerekli.");
        else if (name.Length > StockNameMax) errors.Add($"Ürün adı en fazla {StockNameMax} karakter olabilir.");
        var barcode = Clean(r.Barcode);
        if (barcode.Length > BarcodeMax) errors.Add($"Barkod en fazla {BarcodeMax} karakter olabilir.");
        else if (barcode.Any(char.IsWhiteSpace)) errors.Add("Barkodda boşluk olamaz.");
        if (!allowedVatRates.Contains(r.VatRate))
            errors.Add($"KDV oranı {string.Join(", ", allowedVatRates.Order().Select(v => "%" + v.ToString(CultureInfo.InvariantCulture)))} olabilir.");
        if (r.PriceCurrency is not ("TRY" or "USD")) errors.Add("Fiyat para birimi TL ya da USD olmalı.");
        decimal? price = null;
        if (r.Price is { } p)
        {
            if (p < 0) errors.Add("Fiyat negatif olamaz.");
            else if (r.PriceCurrency is "TRY" or "USD")
            {
                var precision = PricePrecision(r.PriceCurrency);
                // KDV hariç girilen fiyat zaten WOLVOX hassasiyetinde olmalı; KDV dahilden çevrilen o hassasiyete yuvarlanır
                if (!r.PriceIncludesVat && decimal.Round(p, precision) != p)
                    errors.Add($"Fiyat en fazla {precision} ondalık olabilir.");
                price = r.PriceIncludesVat ? Math.Round(p / (1 + r.VatRate / 100m), precision, MidpointRounding.AwayFromZero) : p;
            }
        }
        var (image, ext) = (default(byte[]), default(string));
        if (!string.IsNullOrWhiteSpace(r.ImageBase64))
        {
            (image, ext, var imageError) = DecodeImage(r.ImageBase64);
            if (imageError is not null) errors.Add(imageError);
        }
        if (errors.Count > 0) return (null, errors);
        return (new NormalizedStockCard(name, barcode.Length == 0 ? null : barcode, price, r.PriceCurrency, r.VatRate, r.WebVisible, image, ext), errors);
    }
}
