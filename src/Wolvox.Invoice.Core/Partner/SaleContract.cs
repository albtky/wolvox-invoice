using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Partner;

// Prodos Satış Kapısı v1 (docs/satis-kapisi.md): ürünlerin (MYP = Mila yönetim paneli, UZD, DJP, POT) satış kayıtlarını Mila'ya
// bıraktığı uçlar. Saf kurallar: WOLVOX/EDM/depo bağımlılığı yok. Ürün onaylayamaz, silemez, KDV ve fatura türü belirleyemez.

/// <summary>Ürünün satış kaydı gövdesi. Tutarlar kuruş, KDV hariç; KDV ve birim WOLVOX stok kartından alınır.</summary>
public sealed class SaleRequest
{
    public string ExternalId { get; set; } = "";
    public string Source { get; set; } = "";
    public string? Company { get; set; }
    public SaleCustomer Customer { get; set; } = new();
    public List<SaleLine> Lines { get; set; } = new();
    public long NetTotalKurus { get; set; }
    public string Currency { get; set; } = "";
    public string? Note { get; set; }
}

public sealed class SaleCustomer
{
    public string? MusteriNo { get; set; }
    public string TaxId { get; set; } = "";
    public string Name { get; set; } = "";
    public string? WolvoxCode { get; set; }
}

public sealed class SaleLine
{
    public string ProductCode { get; set; } = "";
    public string Description { get; set; } = "";
    public long Quantity { get; set; }
    public long UnitPriceKurus { get; set; }
    public string? Period { get; set; }
    public string? SourceRef { get; set; }
}

/// <summary>Kalemin Mila'da çözülen karşılığı: ürün eşlemesinden stok kodu, stok kartından birim ve KDV.</summary>
public sealed record SaleResolvedLine(string StockCode, string Unit, decimal VatRate);

/// <summary>Ürün kodu → WOLVOX stok kodu eşlemesi (şirket başına, Mila'da tutulur).</summary>
public sealed record SaleProductMap(string ProductCode, string StockCode, string By, DateTimeOffset At);

/// <summary>Satış kapısı hata kodları (mevcut <see cref="ErrorCodes"/> ve <see cref="UzdErrors"/>'a ek olanlar).</summary>
public static class SaleErrors
{
    public const string UnknownProduct = "UNKNOWN_PRODUCT";
    public const string Unavailable = "UNAVAILABLE";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string SourceNotAllowed = "SOURCE_NOT_ALLOWED";

    /// <summary>Aynı kaydın (revizyon numarası hariç kimlik) serbest olmayan başka revizyonu var.</summary>
    public const string RevisionActive = "REVISION_ACTIVE";
}

/// <summary>Ürüne bildirilen durum adları (<see cref="UzdStates"/> + cari bekleyen).</summary>
public static class SaleStates
{
    public const string CustomerPending = "customer_pending";
}

public static partial class SaleContract
{
    /// <summary>Fatura kaydında (submissions) satış kapısı kimliklerinin öneki; başka kapılar bu kimlikle kayıt açamaz / değiştiremez.</summary>
    public const string Prefix = "API-SAT-";

    public const string Label = "Satış kapısı";
    public const int MaxLines = 200;
    public const int MaxStatusIds = 100;
    public const long MaxAmountKurus = 100_000_000_000;
    public const long MaxQuantity = 1_000_000;
    public const int MaxNoteLength = 200;
    public const int MaxNameLength = 200;
    public static readonly IReadOnlyList<string> Sources = new[] { "UZD", "DJP", "MYP", "POT" };

    /// <summary>Ürünün kimliği en fazla bu uzunlukta (önekle birlikte fatura kimliği 64 karakteri geçmesin).</summary>
    public static readonly int MaxExternalIdLength = InvoiceValidator.MaxExternalIdLength - Prefix.Length;

    [GeneratedRegex(@"^([A-Z]{3})-[A-Z0-9-]+-R([1-9][0-9]{0,3})$", RegexOptions.CultureInvariant)]
    private static partial Regex ExternalIdPattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,63}$", RegexOptions.CultureInvariant)]
    private static partial Regex ProductCodePattern();

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9._-]{0,39}$", RegexOptions.CultureInvariant)]
    private static partial Regex RefPattern();

    [GeneratedRegex(@"^\d{3}$", RegexOptions.CultureInvariant)]
    private static partial Regex CompanyPattern();

    public static bool IsReserved(string? externalId) =>
        externalId is not null && externalId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>Ürün kimliği → fatura kaydı kimliği.</summary>
    public static string InvoiceId(string externalId) => Prefix + externalId;

    /// <summary>Fatura kaydı kimliği → ürün kimliği.</summary>
    public static string ProductId(string invoiceId) => IsReserved(invoiceId) ? invoiceId[Prefix.Length..] : invoiceId;

    /// <summary>Revizyonsuz kimlik (MYP-ABN-000012-R2 → MYP-ABN-000012): aynı kaydın revizyonları bunu paylaşır.</summary>
    public static string BaseId(string externalId) => externalId[..externalId.LastIndexOf("-R", StringComparison.Ordinal)];

    public static int RevisionOf(string externalId) =>
        int.Parse(externalId[(externalId.LastIndexOf("-R", StringComparison.Ordinal) + 2)..], CultureInfo.InvariantCulture);

    /// <summary>Kimlik biçimi geçerli mi; geçerliyse (kaynak, revizyon).</summary>
    public static bool TryParseExternalId(string? externalId, out string source, out int revision)
    {
        source = "";
        revision = 0;
        if (externalId is null || externalId.Length > MaxExternalIdLength) return false;
        var m = ExternalIdPattern().Match(externalId);
        if (!m.Success || externalId.Contains("--", StringComparison.Ordinal)) return false;
        source = m.Groups[1].Value;
        revision = int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        return true;
    }

    public static bool IsProductCode(string? code) => code is not null && ProductCodePattern().IsMatch(code);

    /// <summary>JSON → gövde. Tanınmayan alan, yanlış tip ve null nesneler hata (400).</summary>
    public static (SaleRequest? Request, string? Error) Parse(string json)
    {
        try
        {
            var r = JsonSerializer.Deserialize<SaleRequest>(json, InvoiceJson.Options);
            if (r is null) return (null, "Boş gövde.");
            if (r.Customer is null || r.Lines is null || r.Lines.Any(l => l is null)) return (null, "customer / lines null olamaz.");
            if (r.ExternalId is null || r.Source is null || r.Currency is null || r.Customer.TaxId is null || r.Customer.Name is null
                || r.Lines.Any(l => l.ProductCode is null || l.Description is null))
                return (null, "Zorunlu metin alanı null olamaz.");
            return (r, null);
        }
        catch (JsonException ex) { return (null, $"JSON: {ex.Message.Split('\n')[0]}"); }
    }

    /// <summary>Gövdenin ayrıştırılmış halinin özeti: boşluk ve anahtar sırası önemsiz, kalem sırası ve tüm alanlar önemli.</summary>
    public static string BodyHash(SaleRequest r) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(InvoiceJson.Serialize(r))));

    /// <summary>Kayıt açılmadan önceki denetim (kimlik, kaynak, şirket): sorun varsa 422 iletileri.</summary>
    public static List<string> IdentityProblems(SaleRequest r, string allowedSource)
    {
        var errors = new List<string>();
        if (!TryParseExternalId(r.ExternalId, out var source, out _))
            errors.Add($"external_id: {{ÜRÜN}}-{{kayıt}}-R{{revizyon}} biçiminde, en fazla {MaxExternalIdLength} karakter olmalı (ör. MYP-ABN-000012-R1)");
        else if (source != r.Source) errors.Add("external_id: öneki source ile aynı olmalı");
        if (!Sources.Contains(r.Source)) errors.Add($"source: {string.Join(", ", Sources)} olmalı");
        else if (r.Source != allowedSource) errors.Add($"source: bu anahtar yalnız {allowedSource} kaydı bırakabilir");
        if (r.Company is null || !CompanyPattern().IsMatch(r.Company)) errors.Add("company: üç haneli şirket kodu zorunlu (ör. 001)");
        return errors;
    }

    /// <summary>İş kuralları (422). Dönen kod: VALIDATION_ERROR ya da TOTAL_MISMATCH; sorun yoksa (null, boş liste).</summary>
    public static (string? Code, List<string> Errors) BusinessProblems(SaleRequest r)
    {
        var errors = new List<string>();
        if (r.Currency != "TRY") errors.Add("currency: bu sürümde yalnız TRY");
        var tax = r.Customer.TaxId.Trim();
        if (!(tax.Length == 10 && TaxIdValidator.IsValidVkn(tax)) && !(tax.Length == 11 && TaxIdValidator.IsValidTckn(tax)))
            errors.Add("customer.tax_id: geçerli bir VKN (10) ya da TCKN (11) değil");
        var name = r.Customer.Name.Trim();
        if (name.Length is 0 or > MaxNameLength || name.Any(char.IsControl)) errors.Add($"customer.name: 1-{MaxNameLength} karakter, tek satır olmalı");
        if (r.Customer.MusteriNo is { } no && !RefPattern().IsMatch(no)) errors.Add("customer.musteri_no: en fazla 40 karakter (harf, rakam, . _ -)");
        if (r.Customer.WolvoxCode is { } wc && (wc.Trim().Length is 0 or > 30 || wc.Any(char.IsControl) || !UzdContract.IsWin1254(wc)))
            errors.Add("customer.wolvox_code: 1-30 karakter olmalı");
        if (r.Note is { } note && (note.Trim().Length > MaxNoteLength || note.Any(char.IsControl) || !UzdContract.IsWin1254(note)))
            errors.Add($"note: en fazla {MaxNoteLength} karakter, tek satır, WOLVOX'un desteklediği karakterler");
        if (r.Lines.Count is 0 or > MaxLines) errors.Add($"lines: 1-{MaxLines} kalem olmalı");
        for (var i = 0; i < r.Lines.Count && i < MaxLines; i++)
        {
            var l = r.Lines[i];
            var p = $"lines[{i}]";
            if (!IsProductCode(l.ProductCode)) errors.Add($"{p}.product_code: harf/rakamla başlayan, en fazla 64 karakter (harf, rakam, . _ -)");
            var d = l.Description.Trim();
            if (d.Length is 0 or > InvoiceItem.DescriptionMaxLength || d.Any(char.IsControl))
                errors.Add($"{p}.description: 1-{InvoiceItem.DescriptionMaxLength} karakter, tek satır olmalı");
            else if (!UzdContract.IsWin1254(d)) errors.Add($"{p}.description: WOLVOX'un desteklemediği karakter içeriyor");
            if (l.Quantity is < 1 or > MaxQuantity) errors.Add($"{p}.quantity: 1-{MaxQuantity} arası tam sayı olmalı");
            if (l.UnitPriceKurus is < 0 or > MaxAmountKurus) errors.Add($"{p}.unit_price_kurus: 0 ya da daha büyük olmalı");
            if (l.Period is not null && !TryParsePeriod(l.Period, out _, out _)) errors.Add($"{p}.period: YYYY-AA-GG/YYYY-AA-GG olmalı (başlangıç ≤ bitiş)");
            if (l.SourceRef is { } sr && !RefPattern().IsMatch(sr)) errors.Add($"{p}.source_ref: en fazla 40 karakter (harf, rakam, . _ -)");
        }
        if (errors.Count > 0) return (ErrorCodes.ValidationError, errors);
        var sum = LinesTotal(r);
        if (sum > MaxAmountKurus) return (ErrorCodes.ValidationError, new List<string> { "Toplam tutar çok büyük." });
        if (sum != r.NetTotalKurus)
            return (ErrorCodes.TotalMismatch, new List<string> { $"net_total_kurus={r.NetTotalKurus}, kalemlerin toplamı (adet × birim fiyat)={sum}" });
        if (sum <= 0) return (ErrorCodes.ValidationError, new List<string> { "Toplamı sıfır olan satış faturaya dönüştürülmez." });
        return (null, errors);
    }

    public static long LinesTotal(SaleRequest r) => r.Lines.Sum(l => l.Quantity * l.UnitPriceKurus);

    public static bool TryParsePeriod(string? period, out DateOnly start, out DateOnly end)
    {
        start = end = default;
        var parts = period?.Split('/') ?? Array.Empty<string>();
        return parts.Length == 2
               && DateOnly.TryParseExact(parts[0], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out start)
               && DateOnly.TryParseExact(parts[1], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out end)
               && start <= end;
    }

    /// <summary>Fatura notu (FATURA.ACIKLAMA_2): kimlik, müşteri no, ürünün notu ve kalem dönemleri, satır satır.</summary>
    public static string InvoiceNote(SaleRequest r)
    {
        var lines = new List<string>
        {
            $"{Label} · {r.ExternalId}" + (string.IsNullOrWhiteSpace(r.Customer.MusteriNo) ? "" : $" · Müşteri no {r.Customer.MusteriNo.Trim()}"),
        };
        if (!string.IsNullOrWhiteSpace(r.Note)) lines.Add(r.Note.Trim());
        for (var i = 0; i < r.Lines.Count; i++)
        {
            var l = r.Lines[i];
            if (!TryParsePeriod(l.Period, out var s, out var e)) continue;
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{i + 1}. kalem dönemi: {s:dd.MM.yyyy} – {e:dd.MM.yyyy}") + (string.IsNullOrWhiteSpace(l.SourceRef) ? "" : $" ({l.SourceRef.Trim()})"));
        }
        return string.Join("\n", lines);
    }

    public static decimal Tl(long kurus) => kurus / 100m;

    /// <summary>
    /// Ürün gövdesi → iç fatura isteği. Fatura türü, para birimi, KDV, birim, tarih Mila'da belirlenir. Cari: personelin seçtiği / ürünün
    /// verdiği WOLVOX kodu, yoksa vergi / TC numarası.
    /// </summary>
    public static InvoiceRequest ToInvoice(SaleRequest r, IReadOnlyList<SaleResolvedLine> resolved, string? customerCodeOnly)
    {
        if (resolved.Count != r.Lines.Count) throw new ArgumentException("Her kalem için çözülmüş stok bilgisi gerekli.", nameof(resolved));
        var tax = r.Customer.TaxId.Trim();
        var customer = customerCodeOnly is not null
            ? new CustomerInfo { Code = customerCodeOnly }
            : tax.Length == 10 ? new CustomerInfo { TaxNumber = tax } : new CustomerInfo { TcNumber = tax };
        return new InvoiceRequest
        {
            ExternalId = InvoiceId(r.ExternalId),
            Customer = customer,
            Invoice = new InvoiceHeader
            {
                Type = "SALE", Currency = "TRY", DocumentCurrency = "TRY", Description = InvoiceNote(r),
                InvoiceDate = null,   // onay günü
                Closed = false,
            },
            Items = r.Lines.Select((l, i) => new InvoiceItem
            {
                StockCode = resolved[i].StockCode, Description = l.Description.Trim(), Quantity = l.Quantity, Unit = resolved[i].Unit,
                UnitPrice = Tl(l.UnitPriceKurus), VatRate = resolved[i].VatRate,
            }).ToList(),
        };
    }
}
