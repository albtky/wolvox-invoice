using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Processing;

namespace Wolvox.Invoice.Api;

/// <summary>Uygulama kökü (.env klasörü): config/edm-supplier.local.json, config/edm-xslt/, docs/diff/edm/.</summary>
public sealed record ApiPaths(string Root);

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
    public object? EInvoice { get; init; }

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

/// <summary>WOLVOX faturasını EDM'ye taslak gönderme sonucu (başarısızlıkta kod + kullanıcıya gösterilecek ileti).</summary>
public sealed record WolvoxEdmSendResult(bool Ok, string? ErrorCode, string? Error, Guid? Uuid, string? EdmNo, bool WrittenBack, List<string> Warnings);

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
    ApiPaths paths,
    ILogger<InvoiceApiService> log)
{
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    private int? _moneyPrecision;

    /// <summary>Şirketin AYAR.PARA_HASSASIYETI değeri (001: 4, 007: 2); okunamazsa 4 (001 varsayılanı). Başarılı okuma önbelleğe alınır.</summary>
    public async Task<int> MoneyPrecisionAsync(CancellationToken ct)
    {
        if (_moneyPrecision is { } cached) return cached;
        try
        {
            var p = (await new WolvoxWriteContextReader(db).ReadSettingsAsync(ct)).MoneyPrecision;
            if (p is >= 0 and <= 6) { _moneyPrecision = p; return p; }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("AYAR.PARA_HASSASIYETI okunamadı ({Type}); {Default} hane kullanılıyor.", ex.GetType().Name, InvoiceCalculator.DefaultPrecision);
        }
        return InvoiceCalculator.DefaultPrecision;
    }

    private async Task<InvoiceProcessor> ProcessorAsync(SubmissionStore s, CancellationToken ct) =>
        new(options, s, new FirebirdCustomerLookup(db), new FirebirdStockLookup(db), moneyPrecision: await MoneyPrecisionAsync(ct));

    public async Task<ProcessingResult> SubmitAsync(InvoiceRequest request, CancellationToken ct) =>
        await (await ProcessorAsync(store, ct)).ProcessAsync(request, ProcessMode.New, ct);

    public async Task<ProcessingResult> ReviseAsync(InvoiceRequest request, CancellationToken ct) =>
        await (await ProcessorAsync(store, ct)).ProcessAsync(request, ProcessMode.Revise, ct);

    public SubmissionRecord? Get(string externalId) => store.Get(externalId);

    /// <summary>Kaydın saklanan isteği (yoksa null).</summary>
    public InvoiceRequest? RequestOf(string externalId) =>
        store.GetRequestJson(externalId) is { } json ? InvoiceJson.Deserialize(json) : null;

    /// <summary>WOLVOX'a yazılmış kayıtlar (önekle; web arayüzü listesi). Yalnızca okuma.</summary>
    public IReadOnlyList<(SubmissionRecord Record, string? RequestJson)> ListWritten(string prefix, DateTimeOffset from, DateTimeOffset to, int limit,
        bool includeHidden = false) =>
        store.ListWritten(prefix, from, to, limit, includeHidden);

    /// <summary>Kaydı Kolay Fatura listelerinden kaldırır (gizler); WOLVOX'taki faturaya dokunmaz.</summary>
    public bool HideRecord(string externalId, string? by) => store.HideSubmission(externalId, by, DateTimeOffset.Now);

    public sealed record Preview(InvoiceResponse Response, decimal? GrandTotal, DvzSummary? Dvz = null);

    /// <summary>Döviz takipli faturada planın döviz karşılıkları (USD belgede e-belgeye giden tutarlar bunlar).</summary>
    public sealed record DvzSummary(string Symbol, decimal Rate, string DocumentCurrency, decimal Subtotal, decimal Vat, decimal Total,
        IReadOnlyList<decimal> LinePrices, IReadOnlyList<decimal> LineTotals);

    private static DvzSummary? DvzOf(PlanBuildResult built)
    {
        var f = built.Plan.RowsOf("FATURA").FirstOrDefault();
        if (built.Rate is null || f is null || Lit(f, "DOVIZ_KULLAN") is not 1) return null;
        decimal D(PlanRow r, string c) => Lit(r, c) is { } v ? Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture) : 0m;
        var lines = built.Plan.RowsOf("FATURAHR").ToList();
        return new DvzSummary(built.Rate.Symbol, built.Rate.Sell, Lit(f, "EFATURA_HESAP") is 2 ? "USD" : "TRY",
            D(f, "TOPLAM_ARA_DVZ"), D(f, "TOPLAM_KDV_DVZ"), D(f, "TOPLAM_GENEL_DVZ"),
            lines.Select(r => D(r, "DVZ_KDV_HARICFY") is var p and not 0 ? p : D(r, "DVZ_FIYATI")).ToList(),
            lines.Select(r => D(r, "DVZ_TOPLAM_TUTAR")).ToList());
    }

    private static object? Lit(PlanRow r, string column) => r.Columns.GetValueOrDefault(column) is Literal l ? l.Value : null;

    /// <summary>
    /// Önizleme (web arayüzü 4. adım): doğrulama + eşleştirme + hesap + yazma planı. Geçici depo kullanılır (external_id
    /// harcanmaz), WOLVOX'a yazılmaz. Onaydaki kontrollerin aynısı (e-belge türü, KAMU) burada da görünür.
    /// </summary>
    public async Task<Preview> PreviewAsync(InvoiceRequest request, CancellationToken ct)
    {
        using var scratch = SubmissionStore.OpenInMemory();
        var check = await (await ProcessorAsync(scratch, ct)).ProcessAsync(request, ProcessMode.New, ct);
        var resp = InvoiceResponse.From(check);
        if (check.Status == InvoiceStatus.Failed) return new Preview(resp, null);
        try
        {
            var parameters = InvoiceWriteService.ParametersFromEnv(request, env, DateTime.Now);
            var built = await new InvoiceWriteService(db).BuildPlanAsync(request, check.Calculation!, check.Customer!.Id, parameters, ct);
            return new Preview(new InvoiceResponse
            {
                ExternalId = request.ExternalId, Status = check.Status, DryRun = true, Customer = resp.Customer, Totals = resp.Totals,
                Warnings = check.Warnings.Concat(built.Plan.Warnings).Distinct().ToList(),
                Plan = new
                {
                    InvoiceTime = parameters.At,
                    Counter = new { built.Counter.Id, built.Counter.Type },
                    Rate = built.Rate is null ? null : new { built.Rate.Symbol, built.Rate.Sell, built.Rate.Date },
                },
            }, check.Calculation!.GrandTotal, DvzOf(built));
        }
        catch (DocumentTypeException ex)
        {
            return new Preview(new InvoiceResponse
            {
                ExternalId = request.ExternalId, Status = check.Status, ErrorCode = ErrorCodes.DocumentTypeMismatch,
                Errors = { ex.Message }, Warnings = check.Warnings, Totals = resp.Totals, Customer = resp.Customer,
            }, check.Calculation!.GrandTotal);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Yapılandırma eksikleri (ör. kapalı faturada WOLVOX_CASH_NAME) de buraya düşer: tutarlar yine gösterilir
            return new Preview(new InvoiceResponse
            {
                ExternalId = request.ExternalId, Status = check.Status, ErrorCode = ErrorCodes.WolvoxUnavailable,
                Errors = { $"Plan kurulamadı: {ex.Message.Split('\n')[0]}" },
                Warnings = check.Warnings, Totals = resp.Totals, Customer = resp.Customer,
            }, check.Calculation?.GrandTotal);
        }
    }

    /// <summary>
    /// WOLVOX'ta elle kesilmiş, gönderilmemiş bir satış faturasını EDM'ye TASLAK yükler (UBL bizim üreticiyle, şirketin kendi satıcı bilgisi ve
    /// EDM hesabıyla) ve EDM'nin verdiği numarayı WOLVOX'a geri yazar (EFATURA_DURUM 2; WOLVOX'un web taslak gönderimiyle aynı alanlar).
    /// GİB'e gönderim yok; kullanıcı EDM portalından gönderir. Çift belge koruması: ETTN deterministik (WOLVOX'taki GUID ya da şirket DB + BLKODU'dan
    /// UUIDv5); yüklemeden önce EDM'de bu ETTN aranır. EDM'de numaralı kayıt varsa yeniden yüklenmez, yalnızca WOLVOX'a geri yazım (uzlaştırma) yapılır.
    /// Yazma izinleri (WriteGuard, EDM_SEND_ENABLED) EDM'ye gidilmeden önce doğrulanır.
    /// </summary>
    public async Task<WolvoxEdmSendResult> SendWolvoxInvoiceToEdmAsync(long invoiceId, CancellationToken ct)
    {
        static WolvoxEdmSendResult Fail(string code, string message, Guid? uuid = null) => new(false, code, message, uuid, null, false, new());
        await _writeLock.WaitAsync(ct);
        try
        {
            Wolvox.Invoice.Edm.EdmOptions edm;
            try { edm = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or UriFormatException)
            { return Fail("EDM_NOT_CONFIGURED", "Bu şirket için EDM bağlantısı yapılandırılmamış."); }
            if (!edm.SendEnabled) return Fail("EDM_DISABLED", "Bu şirkette EDM'ye gönderim kapalı (EDM_SEND_ENABLED).");
            try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }   // numara WOLVOX'a geri yazılacak
            catch (InvalidOperationException ex) { return Fail("WRITE_NOT_ALLOWED", ex.Message); }

            Dictionary<string, object?> f;
            try
            {
                var src = await new GoldenInvoiceReader(db).ReadAsync(invoiceId, ct);
                f = src.Tables["FATURA"][0];
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("WOLVOX faturası okunamadı: {Id} ({Error})", invoiceId, ex.GetType().Name);
                return Fail("NOT_FOUND", "Fatura WOLVOX'ta bulunamadı ya da okunamadı.");
            }
            // Kolay Fatura'dan kesilen fatura kendi e-belge akışıyla yönetilir (çift yükleme olmasın)
            if (store.ListWritten("", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 100_000, includeHidden: true).Any(r => r.Record.WolvoxInvoiceId == invoiceId))
                return Fail("REVISION_NOT_ALLOWED", "Bu fatura Kolay Fatura'dan kesilmiş; e-belge adımı oradan yönetilir.");

            var uuid = Wolvox.Invoice.Adapters.Wolvox.EInvoice.WolvoxEdmSend.Uuid(db.Options.Database, invoiceId, f.GetValueOrDefault("EFATURA_GUID") as string);
            var uuidText = uuid.ToString().ToUpperInvariant();
            var erpNo = (f.GetValueOrDefault("FATURA_NO") as string)?.Trim() ?? "";

            // Önceki deneme EDM'ye yüklemiş ama WOLVOX'a yazamamış olabilir: önce EDM'de bu ETTN
            Wolvox.Invoice.Edm.Generated.INVOICE[] found;
            try
            {
                await using var client = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(edm);
                found = await client.GetOutgoingInvoiceAsync(null, uuidText, Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.XML, headerOnly: true);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("EDM ETTN sorgusu başarısız: {Id} zincir: {Chain}", invoiceId, ErrorText.Chain(ex));
                return Fail("EDM_ERROR", "EDM'ye ulaşılamadı; fatura gönderilmedi. Biraz sonra tekrar deneyin.");
            }

            var problem = Wolvox.Invoice.Adapters.Wolvox.EInvoice.WolvoxEdmSend.Problem(f);
            if (problem is not null && found.Length == 0) return Fail("REVISION_NOT_ALLOWED", problem);

            if (found.Length > 0)
            {
                var no = found[0].ID;
                if (string.IsNullOrWhiteSpace(no))
                    return Fail("EDM_RECORD_EXISTS", $"EDM'de bu ETTN ile numarasız bir kayıt var ({uuidText}); yeniden yüklenmedi. EDM portalından kontrol edin.", uuid);
                if (problem is not null)   // WOLVOX zaten güncellenmiş
                    return Fail("REVISION_NOT_ALLOWED", $"Fatura EDM'de zaten var (no {no}) ve WOLVOX'ta işlenmiş görünüyor.", uuid);
                // Uzlaştırma: EDM'de numaralı taslak var, WOLVOX'a geri yazılmamış → yalnızca geri yazım
                try
                {
                    var wb = await new EBelgeStatusWriter(db.Options).MarkSentAsync(invoiceId, erpNo, new EBelgeSentStatus(no, uuid, DateTime.Now, "SUCCEED", -100), ct);
                    log.LogInformation("WOLVOX faturası EDM kaydıyla uzlaştırıldı: {Id} {No}", invoiceId, no);
                    return new WolvoxEdmSendResult(true, null, null, uuid, no, true, wb.Warnings.Concat(new[] { "EDM'de bu fatura zaten vardı; yeniden yüklenmedi, yalnızca WOLVOX'a numara yazıldı." }).ToList());
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogError("Uzlaştırma geri yazımı başarısız: {Id} ({Error})", invoiceId, ex.GetType().Name);
                    return Fail("EDM_ERROR", $"EDM'de fatura var (no {no}) ama WOLVOX'a yazılamadı: {ex.GetType().Name}.", uuid);
                }
            }

            try
            {
                var r = await new Wolvox.Invoice.Adapters.Wolvox.EInvoice.EInvoiceService(db, paths.Root).LoadDraftAsync(
                    invoiceId, edm, uuid, internetSale: null, generateId: true, writeBack: true, ct);
                log.LogInformation("WOLVOX faturası EDM'ye taslak yüklendi: {Id} → {Uuid} {No} (geri yazım {Wb})", invoiceId, uuid, r.EdmInvoiceNo, r.WrittenBack);
                return new WolvoxEdmSendResult(true, null, null, uuid, r.EdmInvoiceNo, r.WrittenBack, r.Warnings);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError("WOLVOX faturası EDM'ye yüklenemedi: {Id} {Uuid} zincir: {Chain}", invoiceId, uuid, ErrorText.Chain(ex));
                // EDM'nin kendi hata metni (ör. "üretilen fatura numarası daha önce kullanılmış, … yeni seri tanımlamalısınız") kullanıcıya gösterilir; portal akışıyla aynı biçim
                var detail = ex.Message.Split('\n')[0].Trim();
                if (detail.Length > 300) detail = detail[..300];
                // Seri tanısı (istenen seri + EDM'nin seri listesi + öneri) ve sürüm damgası aynı iletide
                var series = ex.Data[Wolvox.Invoice.Adapters.Wolvox.EInvoice.EInvoiceService.NotesKey] is string[] notes ? " " + string.Join(" ", notes) : "";
                if (series.Length > 900) series = series[..900] + "…";
                return Fail("EDM_ERROR", $"EDM'ye taslak yüklenemedi ya da WOLVOX'a yazılamadı ({ex.GetType().Name}: {detail}).{series} EDM'de bu ETTN ile kayıt oluşmuş olabilir; tekrar denerseniz önce EDM'de aranır (çift belge oluşmaz). Sunucu sürümü: {AppVersion.Current}.", uuid);
            }
        }
        finally
        {
            _writeLock.Release();
        }
    }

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
        return await (await ProcessorAsync(store, ct)).ProcessAsync(InvoiceJson.Deserialize(json), ProcessMode.New, ct);
    }

    /// <summary>
    /// Onay: istek yeniden doğrulanır/eşleştirilir (ana veri değişmiş olabilir), plan kurulur.
    /// DRY_RUN veya yazma izni kapalıysa yalnızca plan döner ve kayıt onay bekler durumda kalır.
    /// <paramref name="uploadEInvoice"/> false: e-belge WOLVOX'a yazılır ama EDM'ye yüklenmez (kullanıcı WOLVOX'tan gönderir);
    /// kayıt CREATED kalır, UUID ayrılmadığı için e-invoice/retry de yüklemez.
    /// </summary>
    /// <param name="onLinesWritten">Yazım başarılı olunca fatura satır kimlikleri (SIRA_NO → FATURAHR.BLKODU); hatası yazımı etkilemez.</param>
    public async Task<InvoiceResponse> ApproveAsync(string externalId, CancellationToken ct, bool uploadEInvoice = true,
        Action<IReadOnlyDictionary<int, long>>? onLinesWritten = null)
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
            var check = await (await ProcessorAsync(scratch, ct)).ProcessAsync(request, ProcessMode.New, ct);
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
            PlanBuildResult built;
            try
            {
                built = await service.BuildPlanAsync(request, check.Calculation!, check.Customer!.Id, parameters, ct);
            }
            catch (DocumentTypeException ex)
            {
                store.Audit(check.RequestId, externalId, "approve", "REJECTED", ErrorCodes.DocumentTypeMismatch);
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = rec.Status, ErrorCode = ErrorCodes.DocumentTypeMismatch,
                    Errors = { ex.Message }, Warnings = { "Kayıt onay bekliyor; cari kartı düzeltildikten sonra yeniden onaylanabilir." },
                };
            }
            var planSummary = new
            {
                InvoiceTime = parameters.At,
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

            // Alış faturası ayrı bayrakla (kullanıcı kararı 2026-10-09): kapalıyken kayıt onay bekler, plan döner
            var isPurchase = request.Invoice.Type == "PURCHASE";
            if (isPurchase && !options.AllowPurchaseWrite)
            {
                store.Audit(check.RequestId, externalId, "approve", "REJECTED", ErrorCodes.PurchaseWriteDisabled);
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = rec.Status, ErrorCode = ErrorCodes.PurchaseWriteDisabled, Plan = planSummary,
                    Errors = { "Alış faturası yazımı kapalı (.env WOLVOX_ALLOW_PURCHASE_WRITE=false); WOLVOX'a yazılmadı." },
                };
            }

            WriteGuard.Ensure(options, env, db.Options, productionCapable: true);   // production yalnızca WOLVOX_ALLOW_PRODUCTION_WRITE ile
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
            if (onLinesWritten is not null)
            {
                try { onLinesWritten(LineIds(built.Plan, outcome.Execution.Ids)); }
                catch (Exception ex) { log.LogWarning("Satır eşlemesi kaydedilemedi: {ExternalId} ({Error})", externalId, ex.GetType().Name); }
            }

            // e-belge: EDM'ye taslak + WOLVOX'a geri yazım (WOLVOX_EBELGE=true ve EDM_SEND_ENABLED=true ise)
            // Alış faturasında e-belge yok (e-fatura tedarikçinin; EDM'ye hiçbir şey yüklenmez)
            var (status, eInvoice, eWarnings) = isPurchase ? (InvoiceStatus.Created, (object?)null, new List<string>())
                : uploadEInvoice
                ? await EInvoiceStepAsync(externalId, check.RequestId, request, outcome.Execution.InvoiceId, ct)
                : SkippedEInvoice(externalId, check.RequestId);

            return new InvoiceResponse
            {
                ExternalId = externalId, Status = status, EInvoice = eInvoice,
                Wolvox = new { InvoiceId = outcome.Execution.InvoiceId, InvoiceNo = outcome.Execution.InvoiceNo, Rows = outcome.Execution.RowsInserted },
                Verification = new
                {
                    Clean = outcome.VerifiedClean,
                    Error = outcome.VerificationError,
                    Counts = outcome.Verification.GroupBy(v => v.Verdict).ToDictionary(g => g.Key.ToString(), g => g.Count()),
                },
                Warnings = built.Plan.Warnings.Concat(eWarnings).ToList(),
            };
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Plandaki FATURAHR satırlarının SIRA_NO → yazımda alınan BLKODU eşlemesi.</summary>
    public static IReadOnlyDictionary<int, long> LineIds(WritePlan plan, IReadOnlyDictionary<string, long> ids)
    {
        var map = new Dictionary<int, long>();
        foreach (var row in plan.RowsOf("FATURAHR"))
            if (Lit(row, "SIRA_NO") is { } no && row.Columns.GetValueOrDefault("BLKODU") is GeneratorValue g && ids.TryGetValue(g.Alias, out var id))
                map[Convert.ToInt32(no)] = id;
        return map;
    }

    /// <summary>Panel kaydının (Uzaktan Destek) liste bilgisi: cari ve tutar istekte yok, panel kaydından.</summary>
    public Wolvox.Invoice.Core.Partner.UzdRecord? PartnerRecord(string externalId) => store.UzdGet(externalId);

    /// <summary>Satış kapısı kaydı (API-SAT-…); yoksa null.</summary>
    public SaleRecord? SaleRecord(string externalId) => store.SatGet(externalId);

    /// <summary>Kullanıcı EDM'ye yüklemeyi kapattı: e-belge WOLVOX'ta "gönderilecek" durumda kalır.</summary>
    private (InvoiceStatus, object?, List<string>) SkippedEInvoice(string externalId, string requestId)
    {
        var warnings = new List<string>();
        if (!options.EBelge) return (InvoiceStatus.Created, null, warnings);
        store.Audit(requestId, externalId, "edm", "SKIPPED_BY_USER");
        warnings.Add("EDM'ye taslak yüklenmedi (kullanıcı seçimi). e-belge WOLVOX'ta gönderilecek durumda; WOLVOX'un e-belge gönderim ekranından gönderin.");
        return (InvoiceStatus.Created, null, warnings);
    }

    /// <summary>
    /// Fatura WOLVOX'a yazıldıktan sonra EDM adımı. Hata faturayı geri almaz (yazım commit edildi); kayıt
    /// E_INVOICE_PENDING + EDM_ERROR kalır, ayrılan UUID ile EDM'de sorgulanıp elle uzlaştırılır (otomatik tekrar yok).
    /// </summary>
    private async Task<(InvoiceStatus, object?, List<string>)> EInvoiceStepAsync(string externalId, string requestId,
        InvoiceRequest request, long invoiceId, CancellationToken ct)
    {
        var warnings = new List<string>();
        if (!options.EBelge) return (InvoiceStatus.Created, null, warnings);
        Wolvox.Invoice.Edm.EdmOptions edm;
        try { edm = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (Exception ex) { warnings.Add($"e-belge EDM'ye yüklenmedi: {ex.Message}"); return (InvoiceStatus.Created, null, warnings); }
        if (!edm.SendEnabled)
        {
            warnings.Add("EDM_SEND_ENABLED=false: e-belge EDM'ye yüklenmedi (WOLVOX'ta gönderilecek durumda).");
            return (InvoiceStatus.Created, null, warnings);
        }

        var uuid = Guid.NewGuid();
        if (!store.TryReserveEdmUuid(externalId, uuid))
        {
            warnings.Add("e-belge UUID ayrılamadı (kayıt zaten EDM adımında); yükleme yapılmadı.");
            return (InvoiceStatus.Created, null, warnings);
        }
        store.Audit(requestId, externalId, "edm", "UUID_RESERVED", null, null, $"uuid={uuid}");
        return await LoadEdmDraftAsync(externalId, requestId, request, invoiceId, edm, uuid, warnings, ct);
    }

    private async Task<(InvoiceStatus, object?, List<string>)> LoadEdmDraftAsync(string externalId, string requestId,
        InvoiceRequest request, long invoiceId, Wolvox.Invoice.Edm.EdmOptions edm, Guid uuid, List<string> warnings, CancellationToken ct)
    {
        try
        {
            var r = await new Wolvox.Invoice.Adapters.Wolvox.EInvoice.EInvoiceService(db, paths.Root).LoadDraftAsync(
                invoiceId, edm, uuid, Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.InternetSaleFrom(request),
                generateId: true, writeBack: true, ct);
            var st = r.WrittenBack ? InvoiceStatus.Completed : InvoiceStatus.EInvoicePending;
            store.MarkEInvoice(externalId, st, r.EdmInvoiceNo, r.WrittenBack);
            store.Audit(requestId, externalId, "edm", "DRAFT_LOADED", null, null, $"uuid={uuid} no={r.EdmInvoiceNo} written_back={r.WrittenBack}");
            log.LogInformation("e-belge taslak: {ExternalId} → {Uuid} {No}", externalId, uuid, r.EdmInvoiceNo);
            warnings.AddRange(r.Warnings);
            return (st, new { Uuid = uuid, InvoiceNo = r.EdmInvoiceNo, Draft = true, WrittenBack = r.WrittenBack }, warnings);
        }
        catch (Exception ex)
        {
            store.MarkEInvoice(externalId, InvoiceStatus.EInvoicePending, null, false, "EDM_ERROR");
            store.Audit(requestId, externalId, "edm", "FAILED", "EDM_ERROR", null, ex.GetType().Name);
            log.LogError("e-belge EDM adımı başarısız: {ExternalId} {Uuid} {Chain}", externalId, uuid, ErrorText.Chain(ex));
            warnings.Add($"e-belge EDM adımı başarısız ({ex.GetType().Name}: {ex.Message.Split('\n')[0]}). Fatura WOLVOX'ta yazılı; UUID {uuid} ile EDM'de kontrol edilmeli.");
            // Seri tanısı (EDM numara üretemediyse): istenen seri, EDM'nin seri listesi, öneri; ve hangi sürümün çalıştığı
            if (ex.Data[Wolvox.Invoice.Adapters.Wolvox.EInvoice.EInvoiceService.NotesKey] is string[] notes) warnings.AddRange(notes);
            warnings.Add($"Sunucu sürümü: {AppVersion.Current}.");
            return (InvoiceStatus.EInvoicePending, new { Uuid = uuid, InvoiceNo = (string?)null, Draft = true, WrittenBack = false }, warnings);
        }
    }

    /// <summary>
    /// e-belge adımını yeniden dener (E_INVOICE_PENDING + EDM_ERROR). Aynı UUID kullanılır; EDM'de bu UUID ile kayıt
    /// varsa yeniden YÜKLENMEZ (çift belge yok) — kayıt bilgisi döner, uzlaştırma elle yapılır.
    /// </summary>
    public async Task<InvoiceResponse> RetryEInvoiceAsync(string externalId, CancellationToken ct)
    {
        await _writeLock.WaitAsync(ct);
        try
        {
            var rec = store.Get(externalId);
            if (rec is null) return new InvoiceResponse { ExternalId = externalId, ErrorCode = ErrorCodes.NotFound };
            if (rec.Status != InvoiceStatus.EInvoicePending || rec.EdmUuid is null || rec.EdmInvoiceNo is not null || rec.WolvoxInvoiceId is null)
                return new InvoiceResponse
                {
                    ExternalId = externalId, Status = rec.Status, ErrorCode = ErrorCodes.RevisionNotAllowed,
                    Errors = { $"e-belge yeniden denenemez (durum {rec.Status}, UUID {rec.EdmUuid ?? "-"}, no {rec.EdmInvoiceNo ?? "-"})." },
                };
            var edm = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
            if (!edm.SendEnabled)
                return new InvoiceResponse { ExternalId = externalId, Status = rec.Status, ErrorCode = "EDM_DISABLED", Errors = { "EDM_SEND_ENABLED=false." } };
            var uuid = Guid.Parse(rec.EdmUuid);
            // Numara gelirse WOLVOX'a geri yazılacak: yazma izinleri EDM'ye gitmeden önce doğrulanır
            try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
            catch (InvalidOperationException ex)
            {
                return new InvoiceResponse { ExternalId = externalId, Status = rec.Status, ErrorCode = "WRITE_NOT_ALLOWED", Errors = { ex.Message } };
            }

            // EDM'de bu UUID var mı? (önceki deneme yanıt alamadan yüklemiş olabilir)
            await using (var client = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(edm))
            {
                var found = await client.GetOutgoingInvoiceAsync(null, rec.EdmUuid, Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.XML, headerOnly: true);
                if (found.Length > 0)
                    return new InvoiceResponse
                    {
                        ExternalId = externalId, Status = rec.Status, ErrorCode = "EDM_RECORD_EXISTS",
                        Errors = { $"EDM'de bu UUID ile kayıt var (no {found[0].ID ?? "-"}, durum {found[0].HEADER?.STATUS}); yeniden yüklenmedi, elle uzlaştırılmalı." },
                    };
            }

            var request = InvoiceJson.Deserialize(store.GetRequestJson(externalId) ?? throw new InvalidOperationException("Saklanan istek yok."));
            var requestId = Guid.NewGuid().ToString("N");
            store.Audit(requestId, externalId, "edm", "RETRY", null, null, $"uuid={uuid}");
            var (status, eInvoice, warnings) = await LoadEdmDraftAsync(externalId, requestId, request, rec.WolvoxInvoiceId.Value, edm, uuid, new List<string>(), ct);
            return new InvoiceResponse { ExternalId = externalId, Status = status, EInvoice = eInvoice, Warnings = warnings };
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
