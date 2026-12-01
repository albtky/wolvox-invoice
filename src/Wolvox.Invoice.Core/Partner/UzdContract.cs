using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Partner;

// Uzaktan Destek Paneli → Mila sözleşmesi v1 (docs/uzaktan-destek-entegrasyonu.md). Saf kurallar: WOLVOX/EDM/depo bağımlılığı yok.

/// <summary>Panelin taslak gövdesi (dar model: fatura türü, tahsilat, stok, KDV, tarih panelden alınmaz).</summary>
public sealed class UzdRequest
{
    public string ExternalId { get; set; } = "";
    public string Period { get; set; } = "";
    public long PanelCustomerId { get; set; }
    public int Sequence { get; set; }
    public int Revision { get; set; }
    public string StatementNo { get; set; } = "";
    public UzdCustomer Customer { get; set; } = new();
    public List<UzdLine> Lines { get; set; } = new();
    public long NetTotalKurus { get; set; }

    /// <summary>Faturayı kesecek şirket kodu; yoksa panel kapısının varsayılan şirketi. İçerik özetine girmez.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Company { get; set; }
}

public sealed class UzdCustomer
{
    public string TaxId { get; set; } = "";
    public string? WolvoxCode { get; set; }
    public string? Name { get; set; }
}

public sealed class UzdLine
{
    public long TicketNo { get; set; }
    public DateOnly? Date { get; set; }
    public string Title { get; set; } = "";
    public long AmountKurus { get; set; }
}

/// <summary>Mila'da onaydan önce düzenlenen fatura kalemi: bir ya da (birleştirildiyse) birkaç panel talebi.</summary>
public sealed class UzdEditLine
{
    public List<long> TicketNos { get; set; } = new();
    public string Title { get; set; } = "";
    public long AmountKurus { get; set; }
}

/// <summary>Panel API hata kodları (mevcut <see cref="ErrorCodes"/>'a ek olanlar).</summary>
public static class UzdErrors
{
    public const string PeriodAlreadyActive = "PERIOD_ALREADY_ACTIVE";
    public const string PartnerNotConfigured = "PARTNER_NOT_CONFIGURED";
    public const string RateLimited = "RATE_LIMITED";
    public const string RequestExpired = "REQUEST_EXPIRED";
    public const string CompanyUnavailable = "COMPANY_UNAVAILABLE";
    public const string CompanyNotAllowed = "COMPANY_NOT_ALLOWED";
    public const string CustomerPassive = "CUSTOMER_PASSIVE";

    /// <summary>
    /// YALNIZ depoda: "cari bekliyor" işareti (yeni alımlarda). Panele hep CUSTOMER_NOT_FOUND + customer_pending olarak gider; böylece bu
    /// sürümden önce "cari bulunamadı" ile kalmış eski kayıtlar bekleyen sayılmaz (panel onları serbest bildi).
    /// </summary>
    public const string CustomerPendingMarker = "CUSTOMER_PENDING";
}

public static class UzdContract
{
    /// <summary>Bu önek yalnız panel kapısına ayrılır; başka kapılar bu kimlikle kayıt açamaz / değiştiremez.</summary>
    public const string Prefix = "API-UZD-";

    public const string Label = "Uzaktan Destek";
    public const int MaxLines = 500;
    public const long MaxAmountKurus = 100_000_000_000;
    public const int MaxStatementNoLength = 40;
    public static readonly TimeSpan SentAtTolerance = TimeSpan.FromSeconds(120);

    /// <summary>Yarıda kalmış alım bu süreden eskiyse "alım başarısız" sayılır.</summary>
    public static readonly TimeSpan IntakeStaleAfter = TimeSpan.FromMinutes(5);

    private static readonly string[] Months =
        { "Ocak", "Şubat", "Mart", "Nisan", "Mayıs", "Haziran", "Temmuz", "Ağustos", "Eylül", "Ekim", "Kasım", "Aralık" };

    public static bool IsReserved(string? externalId) =>
        externalId is not null && externalId.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase);

    public static string ExternalId(string period, long panelCustomerId, int sequence, int revision) =>
        string.Create(CultureInfo.InvariantCulture, $"{Prefix}{period}-{panelCustomerId:D4}-S{sequence}-R{revision}");

    public static bool TryParsePeriod(string? period, out int year, out int month)
    {
        year = month = 0;
        if (period is not { Length: 7 } || period[4] != '-') return false;
        if (!period.AsSpan(0, 4).ContainsOnlyDigits() || !period.AsSpan(5, 2).ContainsOnlyDigits()) return false;
        year = int.Parse(period.AsSpan(0, 4), NumberStyles.None, CultureInfo.InvariantCulture);
        month = int.Parse(period.AsSpan(5, 2), NumberStyles.None, CultureInfo.InvariantCulture);
        return year is >= 2000 and <= 2100 && month is >= 1 and <= 12;
    }

    private static bool ContainsOnlyDigits(this ReadOnlySpan<char> s)
    {
        foreach (var c in s) if (!char.IsAsciiDigit(c)) return false;
        return true;
    }

    /// <summary>"2026-11" → "Kasım 2026"; geçersizse dönemin kendisi.</summary>
    public static string PeriodName(string period) =>
        TryParsePeriod(period, out var y, out var m) ? $"{Months[m - 1]} {y}" : period;

    public static string InvoiceNote(UzdRequest r) => $"{Label} · {PeriodName(r.Period)} · {r.StatementNo.Trim()}";

    // ---------------- WOLVOX'ta kartı olmayan firma ----------------

    /// <summary>Cari açılmasını bekleyen kayıt (Mila'da "Yeni cariler"): alım "cari yok" ile kaldı ve işaretlendi.</summary>
    public static bool IsCustomerPending(UzdRecord p) => p.Intake == "failed" && p.IntakeErrorCode == UzdErrors.CustomerPendingMarker;

    /// <summary>Personelin tamamladığı form → Mila "Cari ekle" isteği; numara kayıttan gelir (formdan değiştirilemez), e-belge türünü GİB belirler.</summary>
    public static CustomerCardRequest CardRequestFor(string taxId, string? name, string? taxOffice, string? address, string? city, string? district,
        string? phone, string? email) => new()
    {
        Name = name ?? "", TaxNumber = taxId.Trim(), TaxOffice = taxOffice, Address = address, City = city, District = district,
        Phone = phone, Email = email,
    };

    /// <summary>WOLVOX'un desteklemediği karakter (kart yazımı sonradan patlamasın). Yoksa null.</summary>
    public static string? CharsetProblem(CustomerCardRequest c) =>
        new[] { c.Name, c.TaxOffice, c.Address, c.City, c.District, c.Email }.Any(t => !IsWin1254(CardValidator.Clean(t)))
            ? "WOLVOX'un desteklemediği karakter içeriyor (emoji, özel simge vb.)." : null;

    /// <summary>Gövdenin ayrıştırılmış halinin özeti: boşluk ve anahtar sırası önemsiz, kalem sırası ve tüm alanlar önemli.</summary>
    public static string BodyHash(UzdRequest r)
    {
        // Şirket özet dışında: kayıt zaten ilk gittiği şirkete bağlı; "company" yok / varsayılan aynı içeriktir
        var company = r.Company;
        r.Company = null;
        try { return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(InvoiceJson.Serialize(r)))); }
        finally { r.Company = company; }
    }

    /// <summary>JSON → gövde. Tanınmayan alan, yanlış tip ve null nesneler hata (400).</summary>
    public static (UzdRequest? Request, string? Error) Parse(string json)
    {
        try
        {
            var r = JsonSerializer.Deserialize<UzdRequest>(json, InvoiceJson.Options);
            if (r is null) return (null, "Boş gövde.");
            if (r.Customer is null || r.Lines is null || r.Lines.Any(l => l is null)) return (null, "customer / lines null olamaz.");
            if (r.ExternalId is null || r.Period is null || r.StatementNo is null || r.Customer.TaxId is null || r.Lines.Any(l => l.Title is null))
                return (null, "Zorunlu metin alanı null olamaz.");
            return (r, null);
        }
        catch (JsonException ex) { return (null, $"JSON: {ex.Message.Split('\n')[0]}"); }
    }

    /// <summary>Kayıt açılmadan önceki denetim: kimlik alanları ve kimliğin bu alanlardan kurulana eşitliği (400).</summary>
    public static List<string> IdentityProblems(UzdRequest r)
    {
        var errors = new List<string>();
        if (!TryParsePeriod(r.Period, out _, out _)) errors.Add("period: YYYY-AA biçiminde olmalı");
        if (r.PanelCustomerId <= 0) errors.Add("panel_customer_id: 0'dan büyük olmalı");
        if (r.Sequence <= 0) errors.Add("sequence: 1 ya da daha büyük olmalı");
        if (r.Revision <= 0) errors.Add("revision: 1 ya da daha büyük olmalı");
        if (errors.Count > 0) return errors;
        var expected = ExternalId(r.Period, r.PanelCustomerId, r.Sequence, r.Revision);
        if (expected.Length > InvoiceValidator.MaxExternalIdLength) errors.Add("external_id: çok uzun");
        else if (!string.Equals(r.ExternalId, expected, StringComparison.Ordinal))
            errors.Add($"external_id: alanlarla uyuşmuyor (beklenen {expected})");
        return errors;
    }

    /// <summary>İş kuralları (422). Dönen kod: VALIDATION_ERROR ya da TOTAL_MISMATCH; sorun yoksa boş liste.</summary>
    public static (string? Code, List<string> Errors) BusinessProblems(UzdRequest r)
    {
        var errors = new List<string>();
        var no = r.StatementNo.Trim();
        if (no.Length == 0 || no.Length > MaxStatementNoLength || no.Any(char.IsControl) || !IsWin1254(no))
            errors.Add($"statement_no: 1-{MaxStatementNoLength} karakter olmalı");
        var tax = r.Customer.TaxId.Trim();
        if (!(tax.Length == 10 && TaxIdValidator.IsValidVkn(tax)) && !(tax.Length == 11 && TaxIdValidator.IsValidTckn(tax)))
            errors.Add("customer.tax_id: geçerli bir VKN (10) ya da TCKN (11) değil");
        if (r.Lines.Count is 0 or > MaxLines) errors.Add($"lines: 1-{MaxLines} kalem olmalı");
        var tickets = new HashSet<long>();
        for (var i = 0; i < r.Lines.Count && i < MaxLines; i++)
        {
            var l = r.Lines[i];
            var p = $"lines[{i}]";
            if (l.TicketNo <= 0) errors.Add($"{p}.ticket_no: 0'dan büyük olmalı");
            else if (!tickets.Add(l.TicketNo)) errors.Add($"{p}.ticket_no: aynı talep iki kez gönderilemez");
            if (l.Date is null) errors.Add($"{p}.date: zorunlu");
            var title = l.Title.Trim();
            if (!title.StartsWith(Label, StringComparison.Ordinal)) errors.Add($"{p}.title: \"{Label}\" ile başlamalı");
            if (title.Length > InvoiceItem.DescriptionMaxLength || title.Any(char.IsControl))
                errors.Add($"{p}.title: en fazla {InvoiceItem.DescriptionMaxLength} karakter, tek satır olmalı");
            else if (!IsWin1254(title)) errors.Add($"{p}.title: WOLVOX'un desteklemediği karakter içeriyor");
            if (l.AmountKurus <= 0 || l.AmountKurus > MaxAmountKurus) errors.Add($"{p}.amount_kurus: 0'dan büyük olmalı");
        }
        if (errors.Count > 0) return (ErrorCodes.ValidationError, errors);
        var sum = r.Lines.Sum(l => l.AmountKurus);
        if (sum != r.NetTotalKurus)
            return (ErrorCodes.TotalMismatch, new List<string> { $"net_total_kurus={r.NetTotalKurus}, kalemlerin toplamı={sum}" });
        return (null, errors);
    }

    private static readonly Lazy<Encoding> Win1254 = new(() =>
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(1254, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    });

    public static bool IsWin1254(string s)
    {
        try
        {
            var bytes = Win1254.Value.GetBytes(s);
            return Win1254.Value.GetString(bytes) == s;   // en-yakın-karşılık eşlemesi de reddedilir
        }
        catch (EncoderFallbackException) { return false; }
    }

    /// <summary>
    /// İstek tazeliği (X-Sent-At): saat dilimli ISO 8601; alış anından en fazla 120 sn eski ya da ileri.
    /// Dönen: sorun yoksa null; aksi halde (hata kodu, ileti).
    /// </summary>
    public static (string Code, string Message)? CheckSentAt(string? header, DateTimeOffset now)
    {
        var text = header?.Trim() ?? "";
        var hasZone = text.Length > 19 && (text.EndsWith('Z') || text[19..].IndexOfAny(new[] { '+', '-' }) >= 0);
        if (!hasZone || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var sent))
            return (ErrorCodes.ValidationError, "X-Sent-At başlığı zorunlu (saat dilimli ISO 8601).");
        return (now - sent).Duration() > SentAtTolerance
            ? (UzdErrors.RequestExpired, "X-Sent-At 120 saniyelik pencerenin dışında; yeni zamanla yeniden gönderin ve saat eşitlemesini kontrol edin.")
            : null;
    }

    // ---------------- Mila'da kalem düzenleme (onaydan önce; panel gövdesi değişmez, düzenleme ayrı saklanır) ----------------

    public static List<UzdEditLine> OriginalLines(UzdRequest r) =>
        r.Lines.Select(l => new UzdEditLine { TicketNos = new List<long> { l.TicketNo }, Title = l.Title.Trim(), AmountKurus = l.AmountKurus }).ToList();

    /// <summary>Düzenlenen kalemlerin kuralları. Her talep panel gövdesinde olmalı ve en fazla bir kalemde yer almalı; yeni talep eklenemez.</summary>
    public static List<string> EditProblems(UzdRequest body, IReadOnlyList<UzdEditLine>? lines)
    {
        var errors = new List<string>();
        if (lines is null || lines.Count is 0 or > MaxLines) return new List<string> { $"En az 1, en fazla {MaxLines} kalem olmalı." };
        var known = body.Lines.Select(l => l.TicketNo).ToHashSet();
        var used = new HashSet<long>();
        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var p = $"{i + 1}. kalem";
            if (l?.TicketNos is null || l.TicketNos.Count == 0) { errors.Add($"{p}: bağlı talep yok."); continue; }
            foreach (var t in l.TicketNos)
            {
                if (!known.Contains(t)) errors.Add($"{p}: T-{t} panelden gelen gönderimde yok.");
                else if (!used.Add(t)) errors.Add($"{p}: T-{t} birden çok kalemde.");
            }
            var title = l.Title?.Trim() ?? "";
            if (title.Length == 0) errors.Add($"{p}: açıklama boş olamaz.");
            else if (title.Length > InvoiceItem.DescriptionMaxLength || title.Any(char.IsControl))
                errors.Add($"{p}: açıklama en fazla {InvoiceItem.DescriptionMaxLength} karakter, tek satır olmalı.");
            else if (!IsWin1254(title)) errors.Add($"{p}: açıklamada WOLVOX'un desteklemediği karakter var.");
            if (l.AmountKurus <= 0 || l.AmountKurus > MaxAmountKurus) errors.Add($"{p}: tutar 0'dan büyük olmalı.");
        }
        if (errors.Count == 0 && lines.Sum(l => l.AmountKurus) > MaxAmountKurus) errors.Add("Toplam tutar çok büyük.");
        return errors;
    }

    public static bool SameAsOriginal(UzdRequest body, IReadOnlyList<UzdEditLine> lines) =>
        lines.Count == body.Lines.Count && lines.Zip(body.Lines).All(x => x.First.TicketNos.Count == 1 && x.First.TicketNos[0] == x.Second.TicketNo
            && x.First.Title.Trim() == x.Second.Title.Trim() && x.First.AmountKurus == x.Second.AmountKurus);

    /// <summary>Panelin gönderdiği ama hiçbir kalemde yer almayan (faturadan çıkarılan) talepler.</summary>
    public static List<long> RemovedTickets(UzdRequest body, IReadOnlyList<UzdEditLine> lines)
    {
        var used = lines.SelectMany(l => l.TicketNos).ToHashSet();
        return body.Lines.Select(l => l.TicketNo).Where(t => !used.Contains(t)).ToList();
    }

    /// <summary>Toplam panelden gelenle farklıysa ya da talep çıkarıldıysa gerekçe zorunlu.</summary>
    public static bool ReasonRequired(UzdRequest body, IReadOnlyList<UzdEditLine> lines) =>
        lines.Sum(l => l.AmountKurus) != body.NetTotalKurus || RemovedTickets(body, lines).Count > 0;

    /// <summary>Saklanan fatura isteğinin kalemlerini düzenlenmiş kalemlerle değiştirir (stok, birim, KDV aynı kalır; adet 1).</summary>
    public static void ApplyLines(InvoiceRequest invoice, IReadOnlyList<UzdEditLine> lines)
    {
        var template = invoice.Items[0];
        invoice.Items = lines.Select(l => new InvoiceItem
        {
            StockCode = template.StockCode, Description = l.Title.Trim(), Quantity = 1m, Unit = template.Unit,
            UnitPrice = Tl(l.AmountKurus), VatRate = template.VatRate,
        }).ToList();
    }

    public static List<UzdEditLine> ReadLines(string json) => JsonSerializer.Deserialize<List<UzdEditLine>>(json, InvoiceJson.Options) ?? new();

    /// <summary>Onay ekranının gördüğü içeriğin özeti: kalemler düzenlenince değişir, eski ekrandan onay reddedilir.</summary>
    public static string ContentHash(string bodyHash, string? editedLinesJson) =>
        editedLinesJson is null ? bodyHash : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(bodyHash + "|" + editedLinesJson)));

    public static decimal Tl(long kurus) => kurus / 100m;

    public static long Kurus(decimal tl) => (long)Math.Round(tl * 100m, 0, MidpointRounding.AwayFromZero);

    /// <summary>Panel gövdesi → iç fatura isteği. Fatura türü, para birimi, stok, KDV, tarih Mila'da belirlenir.</summary>
    public static InvoiceRequest ToInvoice(UzdRequest r, string stockCode, string unit, decimal vatRate, string? customerCodeOnly)
    {
        var tax = r.Customer.TaxId.Trim();
        var customer = customerCodeOnly is not null
            ? new CustomerInfo { Code = customerCodeOnly }
            : tax.Length == 10 ? new CustomerInfo { TaxNumber = tax } : new CustomerInfo { TcNumber = tax };
        return new InvoiceRequest
        {
            ExternalId = r.ExternalId,
            Customer = customer,
            Invoice = new InvoiceHeader
            {
                Type = "SALE", Currency = "TRY", DocumentCurrency = "TRY", Description = InvoiceNote(r),
                InvoiceDate = null,   // onay günü
                Closed = false,
            },
            Items = r.Lines.Select(l => new InvoiceItem
            {
                StockCode = stockCode, Description = l.Title.Trim(), Quantity = 1m, Unit = unit,
                UnitPrice = Tl(l.AmountKurus), VatRate = vatRate,
            }).ToList(),
        };
    }
}
