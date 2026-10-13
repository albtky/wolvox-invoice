using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Recurring;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Periyodik faturalar (aylık bakım anlaşması, yıllık hosting, aylık VDS kirası…): plan tanımı, hatırlatma durumu, dönemi kapatma.
/// Yalnızca entegrasyonun kendi deposunu (şirket başına SQLite) kullanır; WOLVOX'a yazmaz. Fatura yine sihirbazdan, kullanıcı
/// onayıyla kesilir: bu servis faturayı kendiliğinden KESMEZ (AUTO_INVOICE=false kuralı). Fatura kesilince dönem kapanır ve plan ilerler.
/// </summary>
public sealed class RecurringService(SubmissionStore store, WolvoxDirectory directory, IntegrationOptions options, WebUserStore users,
    ILogger<RecurringService> log)
{
    public const string KindInvoiced = "INVOICED";
    public const string KindSkipped = "SKIPPED";

    private static DateOnly Today => DateOnly.FromDateTime(DateTime.Now);

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    /// <summary>Kalemlerin KDV dahil toplamı (fiyatın girildiği para biriminde, kuruş).</summary>
    public static decimal GrossTotal(IEnumerable<RecurringLine> lines) =>
        Math.Round(lines.Sum(l => l.Quantity * (l.PriceIncludesVat ? l.Price : l.Price * (1 + l.VatRate / 100m))), 2, MidpointRounding.AwayFromZero);

    public static string StateName(DueState s) => s switch { DueState.Overdue => "overdue", DueState.Due => "due", _ => "upcoming" };

    private object Dto(RecurringPlan p, DateOnly today)
    {
        var state = RecurrenceSchedule.State(today, p.NextDue, p.RemindDays);
        return new
        {
            p.Id, p.Title, p.Category, p.CustomerCode, p.CustomerName, p.PeriodMonths, p.NextDue, p.RemindDays, p.PriceCurrency, p.Note,
            p.PeriodBasis,
            NoteResolved = RecurrenceSchedule.ResolveNote(p.Note, p.NextDue, p.PeriodMonths, p.PeriodBasis),
            PeriodLabel = RecurrenceSchedule.PeriodLabel(p.NextDue, p.PeriodMonths, p.PeriodBasis),
            p.Lines, p.Active,
            State = p.Active ? StateName(state) : "paused",
            DaysUntil = p.NextDue.DayNumber - today.DayNumber,
            GrossTotal = GrossTotal(p.Lines),
            p.LastDue, p.LastInvoiceNo, p.LastInvoicedAt,
            LastKind = store.RecurringRuns(p.Id, 1).FirstOrDefault().Kind,
        };
    }

    /// <summary>Hatırlatma sayısı: etkin planlardan dönemi gelmiş (gecikmiş + hatırlatma penceresindeki) olanlar.</summary>
    public static int DueCount(IEnumerable<RecurringPlan> plans, DateOnly today) =>
        plans.Count(p => p.Active && RecurrenceSchedule.State(today, p.NextDue, p.RemindDays) != DueState.Upcoming);

    public object List()
    {
        var today = Today;
        var plans = store.ListRecurring();
        return new { Today = today, DueCount = DueCount(plans, today), Items = plans.Select(p => Dto(p, today)).ToList() };
    }

    /// <summary>Yalnızca sayı (üst çubuktaki rozet; her sayfa açılışında).</summary>
    public object Summary()
    {
        var today = Today;
        return new { Today = today, DueCount = DueCount(store.ListRecurring(), today) };
    }

    /// <summary>Girdiyi doğrular; cari ve stokları WOLVOX'ta arar. Hata varsa yanıt, yoksa (plan taslağı için) cari adı.</summary>
    private async Task<(InvoiceResponse? Error, string? CustomerName)> CheckAsync(RecurringInput i, CancellationToken ct)
    {
        var errors = RecurringValidator.Validate(i, options.AllowedVatRates);
        if (errors.Count > 0) return (Fail("VALIDATION_ERROR", errors.ToArray()), null);
        var customer = await directory.CustomerByCodeAsync(i.CustomerCode!, ct);
        if (customer is null) return (Fail("CUSTOMER_NOT_FOUND", $"Cari bulunamadı ya da pasif: {i.CustomerCode!.Trim()}"), null);
        var missing = new List<string>();
        foreach (var code in i.Lines.Select(l => l.StockCode.Trim()).Distinct())
            if (await directory.StockByCodeAsync(code, ct) is null) missing.Add(code);
        if (missing.Count > 0) return (Fail("STOCK_NOT_FOUND", $"Stok bulunamadı ya da pasif: {string.Join(", ", missing)}"), null);
        return (null, customer.Name);
    }

    private static List<RecurringLine> Clean(IEnumerable<RecurringLine> lines) => lines.Select(l => new RecurringLine
    {
        StockCode = l.StockCode.Trim(), Description = string.IsNullOrWhiteSpace(l.Description) ? null : l.Description.Trim(),
        Quantity = l.Quantity, Price = l.Price, PriceIncludesVat = l.PriceIncludesVat, VatRate = l.VatRate,
    }).ToList();

    public async Task<object> CreateAsync(RecurringInput i, string user, string? ip, CancellationToken ct)
    {
        var (error, customerName) = await CheckAsync(i, ct);
        if (error is not null) return error;
        var now = DateTimeOffset.Now;
        var plan = new RecurringPlan(Guid.NewGuid().ToString("N"), i.Title!.Trim(), i.Category!, i.CustomerCode!.Trim(), customerName!,
            i.PeriodMonths, i.NextDue!.Value.Day, i.NextDue.Value, i.RemindDays, i.PriceCurrency!,
            string.IsNullOrWhiteSpace(i.Note) ? null : i.Note.Trim(), Clean(i.Lines), i.Active ?? true,
            null, null, null, null, user, now, now, i.PeriodBasis ?? RecurrenceSchedule.BasisStart);
        store.InsertRecurring(plan);
        users.Audit(user, "recurring_create", "OK", plan.Id, ip, plan.Title);
        log.LogInformation("Periyodik plan eklendi: {User} {Id} {Title}", user, plan.Id, plan.Title);
        return Dto(plan, Today);
    }

    public async Task<object> UpdateAsync(string id, RecurringInput i, string user, string? ip, CancellationToken ct)
    {
        var old = store.GetRecurring(id);
        if (old is null) return Fail("NOT_FOUND", "Plan bulunamadı.");
        var (error, customerName) = await CheckAsync(i, ct);
        if (error is not null) return error;
        // Dönem tarihi değiştiyse çapa günü yeni tarihten; değişmediyse eskisi (31'i olan planın Şubat'ta 28'e inmesi çapayı bozmasın)
        var due = i.NextDue!.Value;
        var anchor = due == old.NextDue ? old.AnchorDay : due.Day;
        var plan = old with
        {
            Title = i.Title!.Trim(), Category = i.Category!, CustomerCode = i.CustomerCode!.Trim(), CustomerName = customerName!,
            PeriodMonths = i.PeriodMonths, PeriodBasis = i.PeriodBasis ?? old.PeriodBasis, AnchorDay = anchor, NextDue = due, RemindDays = i.RemindDays, PriceCurrency = i.PriceCurrency!,
            Note = string.IsNullOrWhiteSpace(i.Note) ? null : i.Note.Trim(), Lines = Clean(i.Lines), Active = i.Active ?? old.Active,
            UpdatedAt = DateTimeOffset.Now,
        };
        if (!store.UpdateRecurring(plan)) return Fail("NOT_FOUND", "Plan bulunamadı.");
        users.Audit(user, "recurring_update", "OK", id, ip, plan.Title);
        return Dto(plan, Today);
    }

    public object Delete(string id, string user, string? ip)
    {
        var old = store.GetRecurring(id);
        if (old is null || !store.DeleteRecurring(id)) return Fail("NOT_FOUND", "Plan bulunamadı.");
        users.Audit(user, "recurring_delete", "OK", id, ip, old.Title);
        return new { Deleted = true };
    }

    /// <summary>Dönemi faturalamadan atlar (örn. anlaşma o ay faturalanmayacak, fatura WOLVOX'tan elle kesildi).</summary>
    public object Skip(string id, string user, string? ip)
    {
        var plan = store.GetRecurring(id);
        if (plan is null) return Fail("NOT_FOUND", "Plan bulunamadı.");
        if (!store.CloseRecurringPeriod(id, plan.NextDue, KindSkipped, null, null, user, DateTimeOffset.Now))
            return Fail("RECURRING_STALE", "Plan başka bir yerden değişti; listeyi yenileyin.");
        users.Audit(user, "recurring_skip", "OK", id, ip, plan.NextDue.ToString("yyyy-MM-dd"));
        return Dto(store.GetRecurring(id)!, Today);
    }

    /// <summary>Faturayı kesmeden önce: plan var, etkin ve fatura planın sıradaki dönemi için mi. Hata metni ya da null.</summary>
    public string? CheckForInvoice(string planId, DateOnly due)
    {
        var plan = store.GetRecurring(planId);
        if (plan is null) return "Periyodik plan bulunamadı (silinmiş olabilir).";
        if (!plan.Active) return "Periyodik plan duraklatılmış.";
        if (plan.NextDue != due)
            return $"Bu dönem ({due:dd.MM.yyyy}) zaten faturalanmış ya da atlanmış; planın sıradaki dönemi {plan.NextDue:dd.MM.yyyy}. Periyodik sayfasını yenileyin.";
        return null;
    }

    /// <summary>Fatura kesildi: dönemi kapatır, planı ilerletir. Başarısızsa false (fatura yine de kesilmiştir; kullanıcıya uyarı verilir).</summary>
    public bool RecordInvoiced(string planId, DateOnly due, string externalId, string? invoiceNo, string user)
    {
        try
        {
            var ok = store.CloseRecurringPeriod(planId, due, KindInvoiced, externalId, invoiceNo, user, DateTimeOffset.Now);
            if (!ok) log.LogWarning("Periyodik plan ilerletilemedi (dönem zaten kapalı ya da plan değişti): {Plan} {Due}", planId, due);
            return ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Periyodik plan ilerletilemedi ({Type}): {Plan} {Due}", ex.GetType().Name, planId, due);
            return false;
        }
    }
}
