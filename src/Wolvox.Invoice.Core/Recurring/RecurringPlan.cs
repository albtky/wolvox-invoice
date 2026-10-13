using System.Globalization;

namespace Wolvox.Invoice.Core.Recurring;

/// <summary>Periyodik fatura planının bir kalemi (web sihirbazındaki satırla aynı alanlar).</summary>
public sealed class RecurringLine
{
    public string StockCode { get; set; } = "";

    /// <summary>Faturada görünecek ad (boşsa stok kartı adı).</summary>
    public string? Description { get; set; }
    public decimal Quantity { get; set; } = 1;
    public decimal Price { get; set; }
    public bool PriceIncludesVat { get; set; }
    public decimal VatRate { get; set; }
}

/// <summary>Arayüzün gönderdiği plan tanımı (oluşturma ve güncelleme).</summary>
public sealed class RecurringInput
{
    public string? Title { get; set; }

    /// <summary>MAINTENANCE (bakım anlaşması) / HOSTING / VDS / OTHER: yalnızca etiket ve filtre.</summary>
    public string? Category { get; set; }
    public string? CustomerCode { get; set; }

    /// <summary>Kaç ayda bir: 1 aylık, 3 üç aylık, 12 yıllık.</summary>
    public int PeriodMonths { get; set; } = 1;

    /// <summary>Faturanın dönemle ilişkisi: START = fatura dönem başında kesilir (dönem fatura tarihinde başlar), END = dönem sonunda kesilir
    /// (dönem fatura tarihinden önce biter: 08.06.2027 tarihli yıllık fatura 08.06.2026 – 07.06.2027 dönemini kapsar). Boşsa START.</summary>
    public string? PeriodBasis { get; set; } = "START";

    /// <summary>Faturalanacak ilk / sıradaki dönem tarihi. Ayın günü bundan alınır (31'i olan ay kısa ise ayın son günü).</summary>
    public DateOnly? NextDue { get; set; }

    /// <summary>Dönem gününden kaç gün önce hatırlatılsın.</summary>
    public int RemindDays { get; set; } = 7;
    public string? PriceCurrency { get; set; } = "TRY";

    /// <summary>Fatura notu; <c>{donem}</c> yer tutucusu dönem adıyla değişir (ör. "Ekim 2026" ya da "01.10.2026 – 30.09.2027").</summary>
    public string? Note { get; set; }
    public bool? Active { get; set; }
    public List<RecurringLine> Lines { get; set; } = new();
}

/// <summary>Kayıtlı periyodik fatura planı.</summary>
public sealed record RecurringPlan(
    string Id, string Title, string Category, string CustomerCode, string CustomerName,
    int PeriodMonths, int AnchorDay, DateOnly NextDue, int RemindDays, string PriceCurrency, string? Note,
    IReadOnlyList<RecurringLine> Lines, bool Active,
    DateOnly? LastDue, string? LastExternalId, string? LastInvoiceNo, DateTimeOffset? LastInvoicedAt,
    string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    string PeriodBasis = RecurrenceSchedule.BasisStart);

public enum DueState
{
    /// <summary>Dönem günü geçti, fatura kesilmedi.</summary>
    Overdue,

    /// <summary>Hatırlatma penceresinde (dönem gününe <c>RemindDays</c> gün ya da daha az kaldı, bugün dahil).</summary>
    Due,
    Upcoming,
}

/// <summary>Dönem hesabı (saf; test edilir).</summary>
public static class RecurrenceSchedule
{
    public static readonly string[] Categories = ["MAINTENANCE", "HOSTING", "VDS", "OTHER"];
    public const int MaxPeriodMonths = 60;
    public const int MaxRemindDays = 60;
    public const int MaxLines = 20;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary><paramref name="from"/>'dan <paramref name="months"/> ay sonrası; gün = çapa günü, ay kısaysa ayın son günü (31 Ocak → 28 Şubat → 31 Mart).</summary>
    public static DateOnly AddMonths(DateOnly from, int months, int anchorDay)
    {
        var first = new DateOnly(from.Year, from.Month, 1).AddMonths(months);
        return new DateOnly(first.Year, first.Month, Math.Min(anchorDay, DateTime.DaysInMonth(first.Year, first.Month)));
    }

    public static DateOnly Next(DateOnly due, int months, int anchorDay) => AddMonths(due, months, anchorDay);

    public static DueState State(DateOnly today, DateOnly nextDue, int remindDays) =>
        nextDue < today ? DueState.Overdue : nextDue <= today.AddDays(remindDays) ? DueState.Due : DueState.Upcoming;

    public const string BasisStart = "START";
    public const string BasisEnd = "END";

    /// <summary>
    /// Dönem adı. START: dönem fatura tarihinde başlar; END: fatura tarihinde biter (son gün fatura tarihinden bir gün önce).
    /// Aylıkta "Ekim 2026", diğerlerinde "01.10.2026 – 30.09.2027".
    /// </summary>
    public static string PeriodLabel(DateOnly due, int months, string? basis = BasisStart)
    {
        var start = basis == BasisEnd ? due.AddMonths(-months) : due;
        if (months == 1) return start.ToString("MMMM yyyy", Tr);
        var end = start.AddMonths(months).AddDays(-1);
        return start.ToString("dd.MM.yyyy", Tr) + " – " + end.ToString("dd.MM.yyyy", Tr);
    }

    /// <summary>Not şablonundaki <c>{donem}</c> yer tutucusunu dönem adıyla değiştirir.</summary>
    public static string? ResolveNote(string? note, DateOnly due, int months, string? basis = BasisStart) =>
        string.IsNullOrWhiteSpace(note) ? null : note.Replace("{donem}", PeriodLabel(due, months, basis), StringComparison.Ordinal).Trim();
}

public static class RecurringValidator
{
    public const int MaxTitle = 80;
    public const int MaxNote = 500;
    public const int MaxDescription = 250;

    /// <summary>Plan tanımının yapısal denetimi (cari/stok varlığı WOLVOX'tan ayrıca denetlenir).</summary>
    public static List<string> Validate(RecurringInput i, IReadOnlyCollection<decimal> allowedVatRates)
    {
        var e = new List<string>();
        if (string.IsNullOrWhiteSpace(i.Title) || i.Title.Trim().Length > MaxTitle) e.Add($"Plan adı 1-{MaxTitle} karakter olmalı.");
        if (i.Category is null || !RecurrenceSchedule.Categories.Contains(i.Category)) e.Add("Tür geçersiz.");
        if (string.IsNullOrWhiteSpace(i.CustomerCode) || i.CustomerCode.Trim().Length > 40) e.Add("Cari seçin.");
        if (i.PeriodMonths is < 1 or > RecurrenceSchedule.MaxPeriodMonths) e.Add($"Periyot 1-{RecurrenceSchedule.MaxPeriodMonths} ay olmalı.");
        if (i.NextDue is null) e.Add("İlk fatura (dönem) tarihi gerekli.");
        if (i.PeriodBasis is not (null or RecurrenceSchedule.BasisStart or RecurrenceSchedule.BasisEnd)) e.Add("Dönem hesabı geçersiz.");
        if (i.RemindDays is < 0 or > RecurrenceSchedule.MaxRemindDays) e.Add($"Hatırlatma 0-{RecurrenceSchedule.MaxRemindDays} gün olmalı.");
        if (i.PriceCurrency is not ("TRY" or "USD")) e.Add("Fiyat para birimi TRY ya da USD olmalı.");
        if (i.Note is { Length: > MaxNote }) e.Add($"Not en fazla {MaxNote} karakter olabilir.");
        if (i.Lines.Count is 0 or > RecurrenceSchedule.MaxLines) e.Add($"1-{RecurrenceSchedule.MaxLines} kalem olmalı.");
        for (var n = 0; n < i.Lines.Count; n++)
        {
            var l = i.Lines[n];
            var p = $"{n + 1}. kalem: ";
            if (string.IsNullOrWhiteSpace(l.StockCode) || l.StockCode.Trim().Length > 40) e.Add(p + "ürün seçin.");
            if (l.Quantity <= 0 || l.Quantity > 1_000_000m) e.Add(p + "adet sıfırdan büyük olmalı.");
            if (l.Price < 0 || l.Price > 1_000_000_000m) e.Add(p + "fiyat geçersiz.");
            if (decimal.Round(l.Price, 4) != l.Price) e.Add(p + "fiyat en fazla 4 ondalık olabilir.");
            if (!allowedVatRates.Contains(l.VatRate)) e.Add(p + $"KDV oranı geçersiz (%{l.VatRate}).");
            if (l.Description is { Length: > MaxDescription }) e.Add(p + $"ad en fazla {MaxDescription} karakter olabilir.");
        }
        return e;
    }
}
