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
    Func<DateOnly>? today = null)
{
    private readonly InvoiceValidator _validator = new(options, today);
    private readonly CustomerMatcher _customerMatcher = new(customers);
    private readonly StockMatcher _stockMatcher = new(stocks);

    public async Task<ProcessingResult> ProcessAsync(InvoiceRequest request, CancellationToken ct = default)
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

        // 2) Idempotency
        ReserveResult reserve;
        try
        {
            reserve = store.TryReserve(result.ExternalId, SubmissionStore.HashRequest(request));
        }
        catch (Exception ex)
        {
            result.Errors.Add($"Entegrasyon deposu erişilemiyor: {ex.GetType().Name}");
            return Fail(result, ErrorCodes.DbUnavailable, reserved: false, sw);
        }

        if (reserve.Outcome == ReserveOutcome.Duplicate)
        {
            var e = reserve.Existing!;
            result.Errors.Add($"external_id daha önce işlendi (durum: {e.Status}, WOLVOX fatura: {e.WolvoxInvoiceNo ?? "-"}).");
            result.Status = InvoiceStatus.Failed;
            result.ErrorCode = ErrorCodes.DuplicateRequest;
            // Mevcut kaydın durumunu değiştirmiyoruz; yalnızca audit.
            TryAudit(result, "reserve", "DUPLICATE", ErrorCodes.DuplicateRequest, sw);
            return result;
        }
        TryAudit(result, "reserve", reserve.Outcome.ToString().ToUpperInvariant(), null, sw);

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
        var calc = InvoiceCalculator.Calculate(request);
        result.Calculation = calc;
        var diffs = InvoiceCalculator.CompareTotals(calc, request.Totals);
        if (diffs.Count > 0)
        {
            result.Errors.AddRange(diffs);
            return Fail(result, ErrorCodes.TotalMismatch, reserved: true, sw);
        }
        if (request.Totals is null)
            result.Warnings.Add("Kaynak toplamı (totals.grand_total) gönderilmedi; tutar karşılaştırması yapılamadı.");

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
