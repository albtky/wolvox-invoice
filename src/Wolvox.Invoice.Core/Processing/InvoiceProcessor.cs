using System.Diagnostics;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Stock;
using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Processing;

public sealed class ProcessingResult
{
    public string RequestId { get; init; } = "";
    public string ExternalId { get; init; } = "";
    public InvoiceStatus Status { get; set; }
    public string? ErrorCode { get; set; }
    public List<string> Errors { get; } = new();
    public List<string> Warnings { get; } = new();
    public CustomerRecord? Customer { get; set; }
    public CalculatedInvoice? Calculation { get; set; }

    /// <summary>Aynı external_id + aynı içerik tekrar geldi; mevcut kaydın durumu döndürüldü (yeni işlem yok).</summary>
    public bool Replayed { get; set; }
}

public enum ProcessMode
{
    /// <summary>Yeni istek: external_id rezerve edilir.</summary>
    New,

    /// <summary>Revizyon: WOLVOX'a yazılmamış kaydın isteği değiştirilir ve yeniden işlenir.</summary>
    Revise,
}

/// <summary>
/// RECEIVED → VALIDATING → CUSTOMER_CHECK → STOCK_CHECK → READY → APPROVAL_REQUIRED
/// Bu fazda WOLVOX'a yazım yoktur; akış READY/APPROVAL_REQUIRED'da durur.
/// </summary>
public sealed class InvoiceProcessor(
    IntegrationOptions options,
    SubmissionStore store,
    ICustomerLookup customers,
    IStockLookup stocks,
    Func<DateOnly>? today = null,
    int moneyPrecision = InvoiceCalculator.DefaultPrecision)   // AYAR.PARA_HASSASIYETI (001: 4, 007: 2): çağıran şirketin ayarından verir
{
    private readonly Func<DateOnly> _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
    private readonly InvoiceValidator _validator = new(options, today);
    private readonly CustomerMatcher _customerMatcher = new(customers);
    private readonly StockMatcher _stockMatcher = new(stocks);

    public async Task<ProcessingResult> ProcessAsync(InvoiceRequest request, CancellationToken ct = default) =>
        await ProcessAsync(request, ProcessMode.New, ct);

    public async Task<ProcessingResult> ProcessAsync(InvoiceRequest request, ProcessMode mode, CancellationToken ct = default)
    {
        var result = new ProcessingResult
        {
            RequestId = Guid.NewGuid().ToString("N"),
            ExternalId = request.ExternalId ?? "",
            Status = InvoiceStatus.Received,
        };
        var sw = Stopwatch.StartNew();

        // 1) Yapısal doğrulama (external_id olmadan rezervasyon yapılamaz)
        result.Status = InvoiceStatus.Validating;
        var issues = _validator.Validate(request);
        if (issues.Count > 0)
        {
            result.Errors.AddRange(issues.Select(i => $"{i.Field}: {i.Message}"));
            return Fail(result, ErrorCodes.ValidationError, reserved: false, sw);
        }

        // 2) Idempotency / revizyon
        var hash = SubmissionStore.HashRequest(request);
        try
        {
            if (mode == ProcessMode.Revise)
            {
                if (store.Get(result.ExternalId) is null)
                {
                    result.Errors.Add("external_id bulunamadı.");
                    result.Status = InvoiceStatus.Failed;
                    result.ErrorCode = ErrorCodes.NotFound;
                    return result;
                }
                if (!store.ReplaceRequest(result.ExternalId, hash, InvoiceJson.Serialize(request)))
                {
                    var e = store.Get(result.ExternalId)!;
                    result.Errors.Add($"Revizyon yapılamaz (durum: {e.Status}, WOLVOX fatura: {e.WolvoxInvoiceNo ?? "-"}). WOLVOX'a yazılmış faturalar WOLVOX'ta düzenlenmeli.");
                    result.Status = e.Status;
                    result.ErrorCode = ErrorCodes.RevisionNotAllowed;
                    TryAudit(result, "revise", "REJECTED", ErrorCodes.RevisionNotAllowed, sw);
                    return result;
                }
                TryAudit(result, "revise", "ACCEPTED", null, sw);
            }
            else
            {
                var reserve = store.TryReserve(result.ExternalId, hash, InvoiceJson.Serialize(request));
                if (reserve.Outcome == ReserveOutcome.Duplicate)
                {
                    var e = reserve.Existing!;
                    if (e.RequestHash == hash)
                    {
                        // Aynı istek tekrar geldi (ör. ağ hatası sonrası yeniden deneme): yeni işlem yapma, mevcut durumu dön
                        result.Status = e.Status;
                        result.ErrorCode = e.ErrorCode;
                        result.Replayed = true;
                        TryAudit(result, "reserve", "REPLAYED", null, sw);
                        return result;
                    }
                    result.Errors.Add($"external_id farklı içerikle daha önce işlendi (durum: {e.Status}, WOLVOX fatura: {e.WolvoxInvoiceNo ?? "-"}). Değişiklik için revizyon kullanın.");
                    result.Status = e.Status; // mevcut kaydın gerçek durumu (bu istek reddedildi, kayıt değişmedi)
                    result.ErrorCode = ErrorCodes.DuplicateRequest;
                    TryAudit(result, "reserve", "DUPLICATE", ErrorCodes.DuplicateRequest, sw);
                    return result;
                }
                TryAudit(result, "reserve", reserve.Outcome.ToString().ToUpperInvariant(), null, sw);
            }
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Entegrasyon deposu erişilemiyor: {ex.GetType().Name}");
            return Fail(result, ErrorCodes.DbUnavailable, reserved: false, sw);
        }

        try
        {
            // 3) Cari
            SetStatus(result, InvoiceStatus.CustomerCheck);
            var cm = await _customerMatcher.MatchAsync(request.Customer, ct);
            if (!cm.Success)
            {
                result.Errors.Add(cm.Message ?? "Cari eşleşmedi.");
                return Fail(result, cm.ErrorCode ?? ErrorCodes.CustomerNotFound, reserved: true, sw);
            }
            result.Customer = cm.Customer;
            TryAudit(result, "customer_check", "OK", null, sw, $"blkodu={cm.Customer!.Id} by={cm.MatchedBy}");

            // 4) Stok
            SetStatus(result, InvoiceStatus.StockCheck);
            var sm = await _stockMatcher.MatchAsync(request.Items, ct);
            result.Warnings.AddRange(sm.Warnings);
            if (!sm.Success)
            {
                if (sm.MissingCodes.Count > 0) result.Errors.Add($"Bulunamayan stok: {string.Join(", ", sm.MissingCodes)}");
                if (sm.InactiveCodes.Count > 0) result.Errors.Add($"Pasif stok: {string.Join(", ", sm.InactiveCodes)}");
                return Fail(result, ErrorCodes.StockNotFound, reserved: true, sw);
            }
            TryAudit(result, "stock_check", "OK", null, sw);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            result.Errors.Add($"Entegrasyon deposu erişilemiyor: {ex.GetType().Name}");
            return Fail(result, ErrorCodes.DbUnavailable, reserved: true, sw);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Mesajın yalnızca ilk satırı: sürücü mesajları bağlantı dizesi/şifre içermez.
            result.Errors.Add($"WOLVOX erişilemiyor: {ex.GetType().Name}: {ex.Message.Split('\n')[0].Trim()}");
            return Fail(result, ErrorCodes.WolvoxUnavailable, reserved: true, sw);
        }

        // 5) Tutarlar
        var calc = InvoiceCalculator.Calculate(request, moneyPrecision, eBelgeRounding: options.EBelge);
        result.Calculation = calc;
        var diffs = InvoiceCalculator.CompareTotals(calc, request.Totals);
        if (diffs.Count > 0)
        {
            result.Errors.AddRange(diffs);
            return Fail(result, ErrorCodes.TotalMismatch, reserved: true, sw);
        }
        if (request.Totals is null)
            result.Warnings.Add("Kaynak toplamı (totals.grand_total) gönderilmedi; tutar karşılaştırması yapılamadı.");
        // Alış faturası e-faturanın kendi tarihini taşır; EDM serisi uyarısı satışa özgü, kur istekte açık verilir
        if (request.Invoice.InvoiceDate is { } invoiceDate && invoiceDate < _today() && request.Invoice.Type != "PURCHASE")
            result.Warnings.Add($"Geriye tarihli fatura ({invoiceDate:dd.MM.yyyy}); kur bu tarihe göre alınır. " +
                $"EDM'de gönderirken son fatura tarihi en geç {invoiceDate:dd.MM.yyyy} olan bir seri seçilmeli." +
                BackdateSeriesNote());

        SetStatus(result, InvoiceStatus.Ready);

        // Cari kartındaki iskonto uygulanmaz (iskontoyu kaynak sistem belirler); ama fatura otomatik kesilmez.
        var forceApproval = false;
        if (result.Customer!.HasCardDiscount)
        {
            result.Warnings.Add("Cari kartında iskonto tanımlı; entegrasyon uygulamadı. WOLVOX ekranında kesilseydi tutar farklı olabilirdi. Onay gerekli.");
            forceApproval = true;
        }

        // 6) Onay. Bu fazda AUTO_INVOICE açık olsa bile yazıcı yok; READY'de bırakılır.
        if (!options.AutoInvoice || forceApproval)
        {
            SetStatus(result, InvoiceStatus.ApprovalRequired);
        }
        else
        {
            result.Warnings.Add("AUTO_INVOICE=true ancak WOLVOX yazma katmanı bu fazda yok; fatura READY durumunda bekliyor.");
        }

        TryAudit(result, "complete", result.Status.ToString().ToUpperInvariant(), null, sw, $"grand_total={calc.GrandTotal}");
        return result;
    }

    /// <summary>
    /// Geriye tarihli uyarısına eklenen cümle: şirkette EDM yan serisi tanımlıysa (EDM_EARSIV_BACKDATE_SERIES / EDM_EFATURA_BACKDATE_SERIES) seçimin kendiliğinden yapıldığı söylenir.
    /// Yalnızca e-belge (EDM) akışında anlamlıdır; belge türü (e-Arşiv / e-Fatura) cari kartına göre belli olur, o yüzden tanımlı olanlar birlikte yazılır.
    /// </summary>
    private string BackdateSeriesNote()
    {
        if (!options.EBelge) return "";
        var parts = new List<string>();
        if (options.EdmBackdateSeriesEArchive is { } a) parts.Add($"e-Arşiv: {a}");
        if (options.EdmBackdateSeriesEInvoice is { } e) parts.Add($"e-Fatura: {e}");
        return parts.Count == 0 ? "" : $" Bu şirkette EDM'ye yüklenirken yan seri kendiliğinden istenir ({string.Join(", ", parts)}).";
    }

    private void SetStatus(ProcessingResult result, InvoiceStatus status)
    {
        result.Status = status;
        store.UpdateStatus(result.ExternalId, status);
    }

    private ProcessingResult Fail(ProcessingResult result, string errorCode, bool reserved, Stopwatch sw)
    {
        result.Status = InvoiceStatus.Failed;
        result.ErrorCode = errorCode;
        if (reserved)
        {
            try { store.UpdateStatus(result.ExternalId, InvoiceStatus.Failed, errorCode); } catch { /* depo hatası zaten raporlanıyor */ }
        }
        TryAudit(result, "fail", "FAILED", errorCode, sw);
        return result;
    }

    private void TryAudit(ProcessingResult r, string step, string status, string? errorCode, Stopwatch sw, string? detail = null)
    {
        try { store.Audit(r.RequestId, string.IsNullOrEmpty(r.ExternalId) ? null : r.ExternalId, step, status, errorCode, sw.ElapsedMilliseconds, detail); }
        catch { /* audit hatası işlemi durdurmaz */ }
    }
}
