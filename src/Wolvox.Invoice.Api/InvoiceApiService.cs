using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Processing;

namespace Wolvox.Invoice.Api;

/// <summary>API yanıtı (snake_case JSON).</summary>
public sealed class InvoiceResponse
{
    public string ExternalId { get; init; } = "";
    public InvoiceStatus? Status { get; init; }
    public string? ErrorCode { get; init; }
    public List<string> Errors { get; init; } = new();
    public List<string> Warnings { get; init; } = new();
    public bool Replayed { get; init; }
    public bool DryRun { get; init; }
    public object? Customer { get; init; }
    public object? Totals { get; init; }
    public object? Wolvox { get; init; }
    public object? Plan { get; init; }
    public object? Verification { get; init; }

    public static InvoiceResponse From(ProcessingResult r) => new()
    {
        ExternalId = r.ExternalId,
        Status = r.Status,
        ErrorCode = r.ErrorCode,
        Errors = r.Errors,
        Warnings = r.Warnings,
        Replayed = r.Replayed,
        Customer = r.Customer is null ? null : new { r.Customer.Id, r.Customer.Code, r.Customer.Name },
        Totals = r.Calculation is null ? null : new
        {
            r.Calculation.Subtotal, r.Calculation.DiscountTotal, r.Calculation.NetTotal,
            r.Calculation.VatTotal, r.Calculation.GrandTotal,
            VatGroups = r.Calculation.VatGroups,
        },
    };
}

/// <summary>
/// API iş mantığı. WOLVOX okumaları READ ONLY; yazma yalnızca onayda, WriteGuard koşulları sağlanırsa.
/// Onaylar tek tek (kilitle) işlenir.
/// </summary>
public sealed class InvoiceApiService(
    IntegrationOptions options,
    IReadOnlyDictionary<string, string> env,
    WolvoxReadOnlyDb db,
    SubmissionStore store,
    DefaultValueProfile? profile,
    ILogger<InvoiceApiService> log)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private InvoiceProcessor Processor(SubmissionStore s) =>
        new(options, s, new FirebirdCustomerLookup(db), new FirebirdStockLookup(db));

    public Task<ProcessingResult> SubmitAsync(InvoiceRequest request, CancellationToken ct) =>
        Processor(store).ProcessAsync(request, ProcessMode.New, ct);

    public Task<ProcessingResult> ReviseAsync(InvoiceRequest request, CancellationToken ct) =>
        Processor(store).ProcessAsync(request, ProcessMode.Revise, ct);

    public SubmissionRecord? Get(string externalId) => store.Get(externalId);

    public InvoiceResponse Cancel(string externalId)
    {
        var rec = store.Get(externalId);
        if (rec is null) return new InvoiceResponse { ExternalId = externalId, ErrorCode = ErrorCodes.NotFound };
        var ok = rec.WolvoxInvoiceId is null && store.TryTransition(externalId, InvoiceStatus.Cancelled,
            InvoiceStatus.Received, InvoiceStatus.Ready, InvoiceStatus.ApprovalRequired, InvoiceStatus.Failed);
        store.Audit(Guid.NewGuid().ToString("N"), externalId, "cancel", ok ? "CANCELLED" : "REJECTED", ok ? null : ErrorCodes.RevisionNotAllowed);
        return ok
            ? new InvoiceResponse { ExternalId = externalId, Status = InvoiceStatus.Cancelled }
            : new InvoiceResponse
            {
                ExternalId = externalId, Status = rec.Status, ErrorCode = ErrorCodes.RevisionNotAllowed,
                Errors = { $"İptal edilemez (durum: {rec.Status}, WOLVOX fatura: {rec.WolvoxInvoiceNo ?? "-"})." },
            };
    }

    /// <summary>FAILED ve WOLVOX'a yazılmamış kaydı saklanan istekle yeniden işler.</summary>
    public async Task<ProcessingResult?> RetryAsync(string externalId, CancellationToken ct)
    {
        var json = store.GetRequestJson(externalId);
        if (json is null) return null;
        return await Processor(store).ProcessAsync(InvoiceJson.Deserialize(json), ProcessMode.New, ct);
    }

    /// <summary>
    /// Onay: istek yeniden doğrulanır/eşleştirilir (ana veri değişmiş olabilir), plan kurulur.
    /// DRY_RUN veya yazma izni kapalıysa yalnızca plan döner ve kayıt onay bekler durumda kalır.
    /// </summary>
    public async Task<InvoiceResponse> ApproveAsync(string externalId, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var rec = store.Get(externalId);
            if (rec is null) return new InvoiceResponse { ExternalId = externalId, ErrorCode = ErrorCodes.NotFound };
            if (rec.Status is not (InvoiceStatus.ApprovalRequired or InvoiceStatus.Ready))
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = rec.Status, ErrorCode = ErrorCodes.RevisionNotAllowed,
                    Errors = { $"Onaylanamaz (durum: {rec.Status}). Yalnızca APPROVAL_REQUIRED / READY onaylanır." },
                };

            var request = InvoiceJson.Deserialize(store.GetRequestJson(externalId)
                ?? throw new InvalidOperationException("Saklanan istek yok."));

            // Güncel ana veriyle yeniden doğrula (geçici depo: asıl kaydın durumu bozulmaz)
            using var scratch = SubmissionStore.OpenInMemory();
            var check = await Processor(scratch).ProcessAsync(request, ProcessMode.New, ct);
            if (check.Status == InvoiceStatus.Failed)
            {
                var resp = InvoiceResponse.From(check);
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = rec.Status, ErrorCode = check.ErrorCode, Errors = resp.Errors,
                    Warnings = { "Onay sırasında yeniden doğrulama başarısız; kayıt onay bekliyor." },
                };
            }

            var service = new InvoiceWriteService(db);
            var parameters = InvoiceWriteService.ParametersFromEnv(request, env, DateTime.Now);
            var built = await service.BuildPlanAsync(request, check.Calculation!, check.Customer!.Id, parameters, ct);
            var planSummary = new
            {
                Counter = new { built.Counter.Id, built.Counter.Type },
                Rate = built.Rate is null ? null : new { built.Rate.Symbol, built.Rate.Buy, built.Rate.Sell, built.Rate.Date },
                Rows = built.Plan.Rows.GroupBy(r => r.Table).ToDictionary(g => g.Key, g => g.Count()),
                Generators = built.Plan.Generators.GroupBy(g => g.Generator).ToDictionary(g => g.Key, g => g.Count()),
                built.Plan.Warnings,
            };

            // Yazma izni yoksa: DRY_RUN — plan döner, kayıt onay bekler
            if (options.DryRun || !options.AllowDirectDbWrite)
            {
                store.Audit(check.RequestId, externalId, "approve", "DRY_RUN");
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = rec.Status, DryRun = true, Plan = planSummary,
                    Warnings = { "DRY_RUN / yazma izni kapalı: WOLVOX'a yazılmadı, kayıt onay bekliyor." },
                    Totals = InvoiceResponse.From(check).Totals, Customer = InvoiceResponse.From(check).Customer,
                };
            }

            WriteGuard.Ensure(options, env, db.Options);
            if (profile is null) throw new InvalidOperationException("config/wolvox-default-zeros.json yüklenemedi; yazma yapılmaz.");
            if (!store.TryTransition(externalId, InvoiceStatus.SendingToWolvox, InvoiceStatus.ApprovalRequired, InvoiceStatus.Ready))
                return new InvoiceResponse { ExternalId = externalId, ErrorCode = ErrorCodes.RevisionNotAllowed, Errors = { "Durum değişti; onay iptal." } };
            store.Audit(check.RequestId, externalId, "approve", "APPROVED");

            WriteOutcome outcome;
            try
            {
                outcome = await service.WriteAsync(built, profile, ct);
            }
            catch (Exception ex)
            {
                store.UpdateStatus(externalId, InvoiceStatus.Failed, ErrorCodes.WolvoxUnavailable);
                store.Audit(check.RequestId, externalId, "write", "FAILED", ErrorCodes.WolvoxUnavailable, null, ex.GetType().Name);
                log.LogError("Yazım başarısız, rollback: {ExternalId} {Error}", externalId, ex.GetType().Name);
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = InvoiceStatus.Failed, ErrorCode = ErrorCodes.WolvoxUnavailable,
                    Errors = { $"Yazım başarısız, geri alındı: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}" },
                };
            }

            store.MarkCreated(externalId, outcome.Execution.InvoiceId, outcome.Execution.InvoiceNo);
            store.Audit(check.RequestId, externalId, "write", "CREATED", null, null,
                $"blkodu={outcome.Execution.InvoiceId} no={outcome.Execution.InvoiceNo} verified={outcome.VerifiedClean}");
            log.LogInformation("WOLVOX faturası oluşturuldu: {ExternalId} → {InvoiceId} {InvoiceNo}",
                externalId, outcome.Execution.InvoiceId, outcome.Execution.InvoiceNo);

            return new InvoiceResponse
            {
                ExternalId = externalId, Status = InvoiceStatus.Created,
                Wolvox = new { InvoiceId = outcome.Execution.InvoiceId, InvoiceNo = outcome.Execution.InvoiceNo, Rows = outcome.Execution.RowsInserted },
                Verification = new
                {
                    Clean = outcome.VerifiedClean,
                    Error = outcome.VerificationError,
                    Counts = outcome.Verification.GroupBy(v => v.Verdict).ToDictionary(g => g.Key.ToString(), g => g.Count()),
                },
                Warnings = built.Plan.Warnings,
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public async Task<(bool StoreOk, bool WolvoxOk)> HealthAsync(CancellationToken ct)
    {
        var storeOk = false;
        try { store.Get("__health__"); storeOk = true; } catch { /* raporlanır */ }
        var wolvoxOk = false;
        try
        {
            wolvoxOk = await db.QueryAsync("SELECT 1 FROM RDB$DATABASE", null, async r => await r.ReadAsync(ct), ct);
        }
        catch { /* raporlanır */ }
        return (storeOk, wolvoxOk);
    }
}
