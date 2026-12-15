using System.Collections.Concurrent;
using System.Globalization;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>
/// Satış kapısı iş mantığı (şirket başına TEK örnek, kilit ortak): ürünlerin satış kaydını alır, Mila'da elle onaylanınca mevcut
/// onay akışıyla faturaya dönüştürür, durumu ürüne bildirir. WOLVOX'a yazan tek yol mevcut onay akışıdır
/// (<see cref="IUzdBackend.ApproveAsync"/>, WriteGuard arkasında); burada başka yazım yoktur. Ürün onaylayamaz, silemez.
/// </summary>
/// <remarks>Durum türetimi Uzaktan Destek kapısıyla ortaktır (<see cref="UzdStatus"/>); kayıtlar ayrı tabloda (sat_records).</remarks>
public sealed class SaleService(SubmissionStore store, IUzdBackend backend, IntegrationOptions options, ILogger<SaleService> log,
    Func<DateTimeOffset>? clock = null)
{
    public const int MaxEdmQueriesPerCall = 25;
    public static readonly TimeSpan EdmFreshFor = UzdService.EdmFreshFor;
    public static readonly TimeSpan EdmFreshForAwaitingSend = UzdService.EdmFreshForAwaitingSend;
    public static readonly TimeSpan AwaitingSendWindow = UzdService.AwaitingSendWindow;
    public static readonly TimeSpan ForcedRefreshInterval = UzdService.ForcedRefreshInterval;
    public static readonly TimeSpan WolvoxPollInterval = UzdService.WolvoxPollInterval;
    public static readonly TimeSpan EdmRetryAfterFailure = UzdService.EdmRetryAfterFailure;

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _wolvoxTriedAt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _edmFailedAt = new(StringComparer.Ordinal);

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.Now;

    /// <summary>Bu şirket satış kapısına açık mı (PARTNER_SALES_COMPANIES); arayüzde "Satış kapısı" sayfası yalnız o zaman görünür.</summary>
    public bool Enabled { get; init; }

    public string? CompanyCode { get; init; }

    /// <summary>Ürün eşlemesini değiştirebilen kullanıcılar (SALES_ADMINS).</summary>
    public IReadOnlyCollection<string> Admins { get; init; } = Array.Empty<string>();

    public bool IsAdmin(string user) => Admins.Contains(user, StringComparer.OrdinalIgnoreCase);

    /// <summary>Ürün kimliği bu şirkette kayıtlı mı (dış sorgu yapmaz).</summary>
    public bool Holds(string productId) => store.SatGet(SaleContract.InvoiceId(productId)) is not null;

    // ---------------- yanıt biçimi ----------------

    /// <summary>Ürüne dönen hata: { error: { code, message, details } }.</summary>
    public static UzdResult Error(int status, string code, IReadOnlyList<string> details) =>
        new(status, new { error = new { code, message = details.Count > 0 ? details[0] : code, details } });

    public static UzdResult Error(int status, string code, params string[] details) => Error(status, code, (IReadOnlyList<string>)details);

    private static UzdResult Unavailable(string message) => Error(503, SaleErrors.Unavailable, message);

    /// <summary>Ürüne bildirilen durum adı: cari bekleyen kayıt ayrı ad alır.</summary>
    public static string StatusOf(UzdView view) => view.CustomerPending ? SaleStates.CustomerPending : view.State;

    // ---------------- alım ----------------

    /// <param name="otherCompanies">Diğer şirketlerdeki revizyon koruması (<see cref="SaleHub"/>); engel varsa kayıt açılmaz.</param>
    public async Task<UzdResult> SubmitAsync(SaleRequest request, CancellationToken ct,
        Func<CancellationToken, Task<(UzdResult? Block, Action? Close)>>? otherCompanies = null)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var id = SaleContract.InvoiceId(request.ExternalId);
            var hash = SaleContract.BodyHash(request);
            var existing = store.SatGet(id);
            if (existing is not null && !CanReevaluate(existing))
                return existing.Core.BodyHash == hash
                    ? Item(existing, replayed: true)
                    : Error(409, ErrorCodes.DuplicateRequest, "Bu kimlik farklı içerikle daha önce alındı; yeni revizyonla gönderin.");

            var (blocked, releasable) = await CheckRevisionsAsync(request.ExternalId, ct);
            if (blocked is not null) return blocked;
            Action? closeElsewhere = null;
            if (otherCompanies is not null)
            {
                var (block, close) = await otherCompanies(ct);
                if (block is not null) return block;
                closeElsewhere = close;
            }

            store.SatBeginIntake(id, request.Source, SaleContract.BaseId(request.ExternalId), SaleContract.RevisionOf(request.ExternalId),
                hash, InvoiceJson.Serialize(request), Now);
            return await EvaluateAsync(request, existing?.ChosenCustomerCode, releasable, closeElsewhere, ct);
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            log.LogError("Satış kapısı: işlem kaydı okunamadı ({Error})", ex.GetType().Name);
            return Unavailable("İşlem kaydı okunamadı; aynı isteği biraz sonra yeniden gönderin.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Revizyon koruması: aynı kaydın (revizyonsuz kimlik) bu şirkette serbest olmayan başka revizyonu varsa ya da daha yeni
    /// revizyonu alınmışsa engel döner. Serbest eski revizyonlar yeni revizyon kabul edilince kapatılmak üzere listelenir.
    /// </summary>
    public async Task<(UzdResult? Block, List<string> Releasable)> CheckRevisionsAsync(string productId, CancellationToken ct)
    {
        var id = SaleContract.InvoiceId(productId);
        var revision = SaleContract.RevisionOf(productId);
        var others = store.SatSameBase(SaleContract.BaseId(productId)).Where(o => o.InvoiceId != id && o.Core.ClosedAt is null).ToList();
        var releasable = new List<string>();
        if (others.Count == 0) return (null, releasable);
        var where = CompanyCode is null ? "" : $", şirket {CompanyCode}";
        if (others.FirstOrDefault(o => o.Revision >= revision) is { } newer)
            return (Error(409, SaleErrors.RevisionActive, $"Bu kaydın aynı ya da daha yeni revizyonu var: {newer.ProductId}{where}."), releasable);
        var unchecked_ = await RefreshAsync(others, forceEdm: true, ct);
        foreach (var other in others)
        {
            var current = store.SatGet(other.InvoiceId)!;
            var view = UzdStatus.Derive(current.Core, backend.Record(current.InvoiceId), Now);
            if (view.Releasable) { releasable.Add(current.InvoiceId); continue; }
            return (unchecked_.Contains(current.InvoiceId)
                ? Unavailable($"Önceki revizyonun WOLVOX/EDM durumu şu an sorulamıyor ({current.ProductId}{where}); biraz sonra yeniden deneyin.")
                : Error(409, SaleErrors.RevisionActive,
                    $"Önceki revizyon hâlâ açık: {current.ProductId} ({StatusOf(view)}{where}). Mila'da reddedilmeden ya da fatura iptal edilmeden yeni revizyon alınmaz."),
                releasable);
        }
        return (null, releasable);
    }

    public void CloseReleased(IReadOnlyCollection<string> invoiceIds) => store.SatClose(invoiceIds, Now);

    /// <summary>Yalnız alım aşamasında kalmış (başarısız ya da yarıda), kapatılmamış, reddedilmemiş, onayı denenmemiş kayıt yeniden değerlendirilir.</summary>
    private bool CanReevaluate(SaleRecord r)
    {
        var p = r.Core;
        return p.ClosedAt is null && p.RejectedAt is null && p.ApprovalStartedAt is null && backend.Record(p.ExternalId)?.WolvoxInvoiceId is null
            && (p.Intake == "failed" || (p.Intake == "processing" && Now - p.IntakeStartedAt > UzdContract.IntakeStaleAfter));
    }

    private async Task<UzdResult> EvaluateAsync(SaleRequest request, string? chosenCode, List<string> releasable, Action? closeElsewhere,
        CancellationToken ct)
    {
        var id = SaleContract.InvoiceId(request.ExternalId);
        UzdResult Fail(int status, string code, IReadOnlyList<string> errors)
        {
            store.SatFailIntake(id, code, errors, Now);
            return Error(status, code, errors);
        }
        UzdResult Fail1(int status, string code, string message) => Fail(status, code, new[] { message });

        try
        {
            var (code, problems) = SaleContract.BusinessProblems(request);
            if (code is not null) return Fail(422, code, problems);

            // Kalemler: ürün eşlemesi → stok kartı (birim, KDV). Eksik eşleme açık hata; ürün düzeltip yeniden gönderir.
            var resolved = new List<SaleResolvedLine>();
            var cache = new Dictionary<string, SaleResolvedLine>(StringComparer.Ordinal);
            foreach (var line in request.Lines)
            {
                if (!cache.TryGetValue(line.ProductCode, out var r))
                {
                    var stockCode = store.SatStockCodeOf(line.ProductCode);
                    if (stockCode is null)
                        return Fail1(422, SaleErrors.UnknownProduct,
                            $"Ürün kodu Mila'da stok kartıyla eşlenmemiş: {line.ProductCode} (Satış kapısı → Ürün eşlemesi).");
                    var stock = await backend.StockAsync(stockCode, ct);
                    if (stock is null || !stock.Active)
                        return Fail1(422, SaleErrors.UnknownProduct, $"{line.ProductCode} ürününün stok kartı bulunamadı ya da pasif: {stockCode}");
                    if (stock.VatRate is not { } vat || !options.AllowedVatRates.Contains(vat))
                        return Fail1(422, ErrorCodes.ValidationError,
                            $"{stockCode} stok kartının KDV oranı ({stock.VatRate?.ToString(CultureInfo.InvariantCulture) ?? "boş"}) desteklenmiyor.");
                    r = new SaleResolvedLine(stockCode, stock.Unit is { Length: > 0 } u && u.Trim().Length > 0 ? u.Trim() : "ADET", vat);
                    cache[line.ProductCode] = r;
                }
                resolved.Add(r);
            }

            var (match, failure) = await MatchAsync(request, chosenCode, ct);
            if (failure is not null)
            {
                // Cari bulunamadı / birden çok kart / uyuşmazlık: kayıt kabul edilir ve personelin cari açmasını ya da seçmesini bekler
                if (failure.Value.Code is ErrorCodes.CustomerNotFound or ErrorCodes.DuplicateCustomer or ErrorCodes.CustomerMismatch)
                {
                    var wait = new[] { CustomerWaitText(failure.Value.Code, failure.Value.Message) };
                    store.SatFailIntake(id, UzdErrors.CustomerPendingMarker, wait, Now);
                    if (releasable.Count > 0) store.SatClose(releasable, Now);
                    closeElsewhere?.Invoke();
                    store.Audit(Guid.NewGuid().ToString("N"), id, "sat_intake", "CUSTOMER_PENDING");
                    return Item(store.SatGet(id)!, replayed: false);
                }
                return Fail1(failure.Value.Status, failure.Value.Code, failure.Value.Message);
            }

            var facts = await backend.CustomerFactsAsync(match!.Id, ct);
            if (CustomerRuleProblem(facts) is { } rule) return Fail1(422, ErrorCodes.DocumentTypeMismatch, rule);

            var invoice = SaleContract.ToInvoice(request, resolved, match.Code.Trim());
            var record = backend.Record(id);
            var revise = record is not null && record.WolvoxInvoiceId is null && record.Status != InvoiceStatus.Failed;
            var result = await backend.SubmitAsync(invoice, revise, ct);
            if (result.ErrorCode is { } error)
            {
                if (error is ErrorCodes.WolvoxUnavailable or ErrorCodes.DbUnavailable) return Fail(503, SaleErrors.Unavailable, result.Errors);
                return Fail(error is ErrorCodes.DuplicateRequest or ErrorCodes.RevisionNotAllowed ? 409 : 422, error, result.Errors);
            }
            if (result.Status is not (InvoiceStatus.ApprovalRequired or InvoiceStatus.Ready))
                return Fail1(422, ErrorCodes.ValidationError, $"Kayıt onay bekler duruma gelmedi ({result.Status}).");

            var calc = result.Calculation ?? InvoiceCalculator.Calculate(invoice, InvoiceCalculator.DefaultPrecision, options.EBelge);
            var warnings = result.Warnings
                .Concat(facts.CurrencySymbol is null ? Array.Empty<string>()
                    : new[] { $"Cari {facts.CurrencySymbol} takipli: fatura TL kesilir, onayda kur girilmesi zorunlu." })
                .Concat(await backend.PreviewWarningsAsync(invoice, ct))
                .Where(w => !w.StartsWith("Kaynak toplamı", StringComparison.Ordinal))
                .Distinct().ToList();

            if (releasable.Count > 0) store.SatClose(releasable, Now);
            closeElsewhere?.Invoke();
            var rates = resolved.Select(r => r.VatRate).Distinct().ToList();
            store.SatAcceptIntake(id, facts.Code, facts.Name, facts.CurrencySymbol, request.NetTotalKurus, UzdContract.Kurus(calc.VatTotal),
                UzdContract.Kurus(calc.GrandTotal), rates.Count == 1 ? rates[0] : null, warnings, Now);
            store.Audit(result.RequestId, id, "sat_intake", "ACCEPTED");
            return Item(store.SatGet(id)!, replayed: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Satış kapısı alımı başarısız: {ExternalId} ({Error})", id, ex.GetType().Name);
            return Fail1(503, SaleErrors.Unavailable, "WOLVOX ya da işlem kaydı şu an erişilemiyor; aynı isteği biraz sonra yeniden gönderin.");
        }
    }

    private static string CustomerWaitText(string code, string message) => code switch
    {
        ErrorCodes.CustomerNotFound => "Bu vergi / TC numarasıyla aktif cari kartı yok; Mila'da cari açılması ya da seçilmesi bekleniyor.",
        ErrorCodes.DuplicateCustomer => $"Bu numarada birden çok aktif cari var; Mila'da doğru kartın seçilmesi bekleniyor. {message}",
        _ => $"Cari eşleşmedi; Mila'da doğru kartın seçilmesi bekleniyor. {message}",
    };

    /// <summary>Cari: personelin seçtiği kod, yoksa ürünün verdiği WOLVOX kodu, yoksa vergi / TC numarası. Kodla bulunanda numara da tutmalı.</summary>
    private async Task<(CustomerRecord? Customer, (int Status, string Code, string Message)? Failure)> MatchAsync(SaleRequest request,
        string? chosenCode, CancellationToken ct)
    {
        var tax = request.Customer.TaxId.Trim();
        var code = chosenCode ?? request.Customer.WolvoxCode?.Trim();
        var info = !string.IsNullOrEmpty(code) ? new CustomerInfo { Code = code }
            : tax.Length == 10 ? new CustomerInfo { TaxNumber = tax } : new CustomerInfo { TcNumber = tax };
        var m = await backend.MatchCustomerAsync(info, ct);
        if (!m.Success)
        {
            var error = m.ErrorCode ?? ErrorCodes.CustomerNotFound;
            return (null, (error == ErrorCodes.DuplicateCustomer ? 409 : 422, error, m.Message ?? "Cari eşleşmedi."));
        }
        var c = m.Customer!;
        if (c.TaxNumber?.Trim() != tax && c.TcNumber?.Trim() != tax)
            return (null, (422, ErrorCodes.CustomerMismatch, $"{c.Code} kartının vergi / TC numarası satıştakiyle uyuşmuyor."));
        return (c, null);
    }

    /// <summary>İlk sürümde desteklenmeyen cariler (Uzaktan Destek kapısıyla aynı kural): dolar dışı döviz takipli ve kamu kurumu.</summary>
    private static string? CustomerRuleProblem(UzdCustomerFacts facts) =>
        facts.CurrencySymbol is { } s && s != "$" ? $"Döviz takipli cari ({s}) satış kapısında desteklenmiyor; faturayı Kolay Fatura'dan kesin."
        : facts.PublicInstitution ? "Kamu kurumu carisi satış kapısında desteklenmiyor; faturayı Kolay Fatura'dan kesin."
        : null;

    // ---------------- durum ----------------

    /// <summary>Kimlik başına durum öğesi (gerekirse WOLVOX/EDM görünümünü tazeler). Bu şirkette olmayan kimlik sonuçta yer almaz.</summary>
    public async Task<IReadOnlyDictionary<string, object>> StatusItemsAsync(IReadOnlyList<string> productIds, CancellationToken ct)
    {
        var found = productIds.Distinct(StringComparer.Ordinal).Select(i => store.SatGet(SaleContract.InvoiceId(i))).OfType<SaleRecord>().ToList();
        await RefreshAsync(found, forceEdm: false, ct, onlyStaleEdm: true, throttle: true);
        return found.ToDictionary(r => r.ProductId, r => ItemBody(store.SatGet(r.InvoiceId)!), StringComparer.Ordinal);
    }

    private UzdResult Item(SaleRecord r, bool replayed) => new(replayed ? 200 : 201, ItemBody(r));

    /// <summary>Ürüne dönen kayıt durumu (alım ve durum sorgusunda aynı biçim).</summary>
    private object ItemBody(SaleRecord r)
    {
        var p = r.Core;
        var s = backend.Record(p.ExternalId);
        var view = UzdStatus.Derive(p, s, Now);
        var written = s?.WolvoxInvoiceId is not null;
        return new
        {
            external_id = r.ProductId,
            company = CompanyCode,
            status = StatusOf(view),
            reason = ReasonOf(p, view),
            releasable = view.Releasable,
            official_no = view.OfficialNo,
            invoice = !written ? null : new { date = p.InvoiceDate, net_kurus = p.InvoiceNetKurus, gross_kurus = p.InvoiceGrossKurus },
            payment = PaymentOf(p, view, written),
            alerts = view.Alerts,
        };
    }

    /// <summary>Durumun gerekçesi (ret gerekçesi, hata ya da cari bekleme nedeni); yoksa null.</summary>
    private static string? ReasonOf(UzdRecord p, UzdView view) =>
        view.State == UzdStates.Rejected ? p.RejectReason
        : view.CustomerPending ? string.Join(" ", p.IntakeErrors)
        : view.State != UzdStates.Failed ? null
        : p.ClosedAt is not null ? "Daha yeni revizyon alındı."
        : view.FailureStage == UzdStatus.StageWrite ? p.ApprovalError ?? "WOLVOX yazımı başarısız; Mila'da kontrol ediliyor."
        : p.IntakeErrors.Count > 0 ? string.Join(" ", p.IntakeErrors) : "Alım yarıda kaldı.";

    private static object? PaymentOf(UzdRecord p, UzdView view, bool written)
    {
        if (!written) return null;
        var gone = view.WolvoxState is UzdWolvox.Deleted or UzdWolvox.Cancelled;
        var payment = gone ? new UzdPayment(UzdPaymentStates.NotApplicable, UzdPaymentBases.None, null, null) : p.Payment ?? UzdPayment.Unknown;
        return new
        {
            state = payment.State, basis = payment.Basis, paid_kurus = payment.PaidKurus, remaining_kurus = payment.RemainingKurus,
            checked_at = p.PaymentCheckedAt?.ToLocalTime(), check_failed = p.PaymentCheckFailed,
        };
    }

    /// <summary>
    /// Yazılmış kayıtların WOLVOX, ödeme ve EDM görünümünü tazeler (salt okunur; Uzaktan Destek kapısıyla aynı aralıklar).
    /// Dönen: bu çağrıda sorulamayan kayıtlar.
    /// </summary>
    private async Task<HashSet<string>> RefreshAsync(IReadOnlyList<SaleRecord> records, bool forceEdm, CancellationToken ct,
        bool onlyStaleEdm = false, bool throttle = false)
    {
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var written = records.Select(r => (Id: r.InvoiceId, Submission: backend.Record(r.InvoiceId)))
            .Where(x => x.Submission?.WolvoxInvoiceId is not null).ToList();
        if (written.Count == 0) return failed;

        var read = !throttle ? written
            : written.Where(x => !_wolvoxTriedAt.TryGetValue(x.Id, out var at) || Now - at >= WolvoxPollInterval).ToList();
        if (read.Count > 0)
        {
            foreach (var (id, _) in read) _wolvoxTriedAt[id] = Now;
            var ids = read.Select(x => x.Submission!.WolvoxInvoiceId!.Value).ToList();
            try
            {
                var states = await backend.ReadInvoicesAsync(ids, ct);
                foreach (var (id, s) in read)
                {
                    var d = states.GetValueOrDefault(s!.WolvoxInvoiceId!.Value);
                    var state = d is null || d.State.Deleted ? UzdWolvox.Deleted : d.State.Cancelled ? UzdWolvox.Cancelled : UzdWolvox.Present;
                    store.SatSetWolvox(id, state, d?.State.EInvoiceNo, NormalizeGuid(d?.State.EInvoiceGuid), d?.Date,
                        d?.NetTl is { } n ? UzdContract.Kurus(n) : null, d?.GrossTl is { } g ? UzdContract.Kurus(g) : null, false, Now);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Satış kapısı durum sorgusu: WOLVOX okunamadı ({Error})", ex.GetType().Name);
                foreach (var (id, _) in read)
                {
                    store.SatSetWolvox(id, null, null, null, null, null, null, true, Now);
                    failed.Add(id);
                }
            }
            try
            {
                var ledgers = await backend.ReadLedgersAsync(ids, ct);
                foreach (var (id, s) in read)
                {
                    var invoiceId = s!.WolvoxInvoiceId!.Value;
                    store.SatSetPayment(id, ledgers.TryGetValue(invoiceId, out var ledger) ? UzdPaymentCalculator.Calculate(invoiceId, ledger) : UzdPayment.Unknown, Now);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Satış kapısı durum sorgusu: ödeme durumu okunamadı ({Error})", ex.GetType().Name);
                foreach (var (id, _) in read) store.SatSetPayment(id, null, Now);
            }
        }

        var due = new List<(string Id, string Uuid, DateTimeOffset? Checked)>();
        foreach (var (id, s) in written)
        {
            var current = store.SatGet(id)!.Core;
            var uuid = NormalizeGuid(s!.EdmUuid) ?? current.WolvoxEInvoiceGuid;
            if (uuid is null) continue;
            var age = current.EdmCheckedAt is { } at ? Now - at : TimeSpan.MaxValue;
            var needed = forceEdm ? age >= ForcedRefreshInterval : !onlyStaleEdm || age >= FreshFor(current, s);
            if (!forceEdm && _edmFailedAt.TryGetValue(id, out var failedAt) && Now - failedAt < EdmRetryAfterFailure) needed = false;
            if (needed) due.Add((id, uuid, current.EdmCheckedAt));
        }
        if (due.Count > 0)
        {
            var batch = due.OrderBy(d => d.Checked ?? DateTimeOffset.MinValue).Take(MaxEdmQueriesPerCall).ToList();
            var statuses = await backend.EdmStatusesAsync(batch.Select(d => d.Uuid).Distinct().ToList(), ct);
            foreach (var d in batch)
            {
                if (statuses.TryGetValue(d.Uuid, out var list))
                {
                    _edmFailedAt.TryRemove(d.Id, out _);
                    store.SatSetEdm(d.Id, UzdEdm.Classify(list), list.Count == 0 ? null : string.Join("; ", list), false, Now);
                }
                else
                {
                    _edmFailedAt[d.Id] = Now;
                    store.SatSetEdm(d.Id, null, null, true, Now);
                    failed.Add(d.Id);
                }
            }
        }

        foreach (var (id, s) in written)
        {
            var view = UzdStatus.Derive(store.SatGet(id)!.Core, s, Now);
            if (view.OfficialNo is { } no) store.SatSetFirstOfficialNo(id, no);
        }
        return failed;
    }

    private TimeSpan FreshFor(UzdRecord p, SubmissionRecord? s) =>
        p.ApprovalStartedAt is { } at && Now - at < AwaitingSendWindow
        && UzdStatus.Derive(p, s, Now).State is UzdStates.NumberedNotSent or UzdStates.WrittenNoNumber
            ? EdmFreshForAwaitingSend : EdmFreshFor;

    private static string? NormalizeGuid(string? value) =>
        Guid.TryParse(value?.Trim().Trim('{', '}'), out var g) ? g.ToString().ToUpperInvariant() : null;

    // ---------------- Mila'da onay / ret ----------------

    private bool Waiting(SaleRecord r)
    {
        var view = UzdStatus.Derive(r.Core, backend.Record(r.InvoiceId), Now);
        return view.State == UzdStates.PendingApproval || view.CustomerPending;
    }

    /// <summary>Menü rozeti: onay ya da cari bekleyen sayısı (WOLVOX / EDM sorulmaz).</summary>
    public UzdResult Summary() => new(200, new { pending = store.SatList(500).Count(Waiting) });

    private static UzdResult StaffError(int status, string code, params string[] errors) => new(status, new { error_code = code, errors });

    public async Task<UzdResult> ListAsync(int limit, CancellationToken ct)
    {
        var records = store.SatList(Math.Clamp(limit, 1, 500));
        await RefreshAsync(records, forceEdm: false, ct, onlyStaleEdm: true);
        return new UzdResult(200, new { source = SaleContract.Label, items = records.Select(r => Row(store.SatGet(r.InvoiceId)!)).ToList() });
    }

    private object Row(SaleRecord r)
    {
        var p = r.Core;
        var s = backend.Record(p.ExternalId);
        var view = UzdStatus.Derive(p, s, Now);
        var (body, _) = SaleContract.Parse(p.BodyJson);
        return new
        {
            id = r.InvoiceId,
            external_id = r.ProductId,
            source = r.Source,
            revision = r.Revision,
            state = view.State,
            failure_stage = view.FailureStage,
            customer_pending = view.CustomerPending,
            releasable = view.Releasable,
            reason = ReasonOf(p, view),
            customer = new
            {
                name = p.CustomerName ?? body?.Customer.Name.Trim(),
                code = p.CustomerCode,
                tax_id = body?.Customer.TaxId.Trim(),
                musteri_no = body?.Customer.MusteriNo,
                currency = p.CurrencySymbol,
            },
            totals = new { net_kurus = p.NetKurus ?? body?.NetTotalKurus, vat_kurus = p.VatKurus, gross_kurus = p.GrossKurus },
            warnings = p.Warnings,
            approval_error = p.ApprovalError,
            rejection = p.RejectedAt is { } at ? new { reason = p.RejectReason, by = p.RejectedBy, at } : null,
            closed = p.ClosedAt is not null,
            wolvox_no = s?.WolvoxInvoiceNo,
            official_no = view.OfficialNo,
            wolvox_state = view.WolvoxState,
            edm_state = view.EdmState,
            alerts = view.Alerts,
            payment = PaymentOf(p, view, s?.WolvoxInvoiceId is not null),
            created_at = p.CreatedAt,
        };
    }

    public async Task<UzdResult> DetailAsync(string invoiceId, CancellationToken ct)
    {
        var r = store.SatGet(invoiceId);
        if (r is null) return StaffError(404, ErrorCodes.NotFound, "Kayıt bulunamadı.");
        await RefreshAsync(new[] { r }, forceEdm: false, ct, onlyStaleEdm: true);
        r = store.SatGet(invoiceId)!;
        var p = r.Core;
        var s = backend.Record(invoiceId);
        var view = UzdStatus.Derive(p, s, Now);
        var (body, _) = SaleContract.Parse(p.BodyJson);
        var open = p.ClosedAt is null && p.RejectedAt is null;
        return new UzdResult(200, new
        {
            source = SaleContract.Label,
            record = Row(r),
            content_hash = p.BodyHash,
            can_approve = open && p.Intake == "accepted" && (view.State == UzdStates.PendingApproval || view.FailureStage == UzdStatus.StageWrite),
            can_reject = CanReject(p, s, view),
            customer_form = body is not null && view.CustomerPending && open
                ? new { name = body.Customer.Name.Trim(), tax_number = body.Customer.TaxId.Trim(), chosen = r.ChosenCustomerCode } : null,
            invoice_note = body is null ? null : SaleContract.InvoiceNote(body),
            note = body?.Note,
            lines = body?.Lines.Select(l => new
            {
                product_code = l.ProductCode, stock_code = store.SatStockCodeOf(l.ProductCode), description = l.Description.Trim(),
                quantity = l.Quantity, unit_price_kurus = l.UnitPriceKurus, amount_kurus = l.Quantity * l.UnitPriceKurus, period = l.Period,
                source_ref = l.SourceRef,
            }).ToList(),
        });
    }

    private static bool CanReject(UzdRecord p, SubmissionRecord? s, UzdView view) =>
        p.ClosedAt is null && p.RejectedAt is null && s?.WolvoxInvoiceId is null
        && (view.CustomerPending || (p.Intake == "accepted" && view.State is UzdStates.PendingApproval or UzdStates.Failed));

    /// <summary>
    /// Mila'da onay: kullanıcı gördüğü içeriğin özetini gönderir; mevcut onay akışı çalışır. Yazımı başarısız kayıt yalnız
    /// <paramref name="confirmNotInWolvox"/> ile (WOLVOX'ta fatura oluşmadığı elle kontrol edildi) yeniden denenir.
    /// </summary>
    public async Task<(UzdResult Result, InvoiceStatus? Status)> ApproveAsync(string invoiceId, string? contentHash, bool confirmNotInWolvox,
        decimal? exchangeRate, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var r = store.SatGet(invoiceId);
            if (r is null) return (StaffError(404, ErrorCodes.NotFound, "Kayıt bulunamadı."), null);
            var p = r.Core;
            var view = UzdStatus.Derive(p, backend.Record(invoiceId), Now);
            var retry = view.FailureStage == UzdStatus.StageWrite;
            if (p.ClosedAt is not null || p.Intake != "accepted" || !(view.State == UzdStates.PendingApproval || retry))
                return (StaffError(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt onaylanamaz (durum: {StatusOf(view)})."), null);
            if (!string.Equals(contentHash, p.BodyHash, StringComparison.Ordinal))
                return (StaffError(409, "CONTENT_CHANGED", "Kayıt siz bakarken değişti; ayrıntıyı yeniden açın."), null);
            if (retry && !confirmNotInWolvox)
                return (StaffError(409, "CONFIRM_REQUIRED",
                    "Önceki yazım başarısız. Yeniden denemeden önce WOLVOX'ta bu faturanın oluşmadığını kontrol edip onaylayın."), null);

            var (body, _) = SaleContract.Parse(p.BodyJson);
            if (body is null) return (StaffError(409, ErrorCodes.RevisionNotAllowed, "Saklanan satış kaydı okunamadı."), null);
            var (match, failure) = await MatchAsync(body, r.ChosenCustomerCode, ct);
            if (failure is { } f) return (StaffError(422, f.Code, f.Message), null);
            var facts = await backend.CustomerFactsAsync(match!.Id, ct);
            if (CustomerRuleProblem(facts) is { } rule) return (StaffError(422, ErrorCodes.DocumentTypeMismatch, rule), null);

            var rate = facts.CurrencySymbol is null ? null : exchangeRate;
            if (facts.CurrencySymbol is not null && rate is null)
                return (StaffError(422, "RATE_REQUIRED", $"Cari {facts.CurrencySymbol} takipli: onay için kur girin (1 {facts.CurrencySymbol} = ? TL)."), null);
            if (rate is { } r0 && (r0 <= 0 || r0 >= 10000 || decimal.Round(r0, 4) != r0))
                return (StaffError(422, ErrorCodes.ValidationError, "exchange_rate: 0'dan büyük, en fazla 4 ondalık olmalı."), null);

            if (retry || rate is not null)
            {
                var again = await backend.PrepareApprovalAsync(invoiceId, rate, null, ct);
                if (again is null || again.ErrorCode is not null)
                    return (StaffError(422, again?.ErrorCode ?? ErrorCodes.NotFound, again?.Errors.ToArray() ?? new[] { "Kayıt yeniden işlenemedi." }), null);
            }

            store.SatMarkApprovalStarted(invoiceId, Now);
            var result = await backend.ApproveAsync(invoiceId, _ => { }, ct);
            store.SatSetApprovalError(invoiceId, result.Errors.Count > 0 ? string.Join(" ", result.Errors) : null, Now);
            var after = UzdStatus.Derive(store.SatGet(invoiceId)!.Core, backend.Record(invoiceId), Now);
            return (new UzdResult(200, new
            {
                ok = result.ErrorCode is null && !result.DryRun,
                id = invoiceId,
                state = after.State,
                dry_run = result.DryRun,
                error_code = result.ErrorCode,
                errors = result.Errors,
                warnings = result.Warnings,
                wolvox = result.Wolvox,
                e_invoice = result.EInvoice,
            }), backend.Record(invoiceId)?.Status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Satış onayı başarısız: {ExternalId} ({Error})", invoiceId, ex.GetType().Name);
            return (StaffError(503, ErrorCodes.WolvoxUnavailable, $"Onay tamamlanamadı: {ex.Message.Split('\n')[0].Trim()} Kaydın durumunu kontrol edin."), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Cari bekleyen kaydın numarası ve satıştaki ad (cari açma formu). Kayıt cari beklemiyorsa hata.</summary>
    public (UzdResult? Error, string TaxId, string Name) PendingCustomer(string invoiceId)
    {
        var r = store.SatGet(invoiceId);
        if (r is null) return (StaffError(404, ErrorCodes.NotFound, "Kayıt bulunamadı."), "", "");
        var view = UzdStatus.Derive(r.Core, backend.Record(invoiceId), Now);
        var (body, _) = SaleContract.Parse(r.Core.BodyJson);
        if (!view.CustomerPending || body is null || r.Core.ClosedAt is not null || r.Core.RejectedAt is not null)
            return (StaffError(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt cari beklemiyor (durum: {StatusOf(view)})."), "", "");
        return (null, body.Customer.TaxId.Trim(), body.Customer.Name.Trim());
    }

    /// <summary>Cari açılmadan önce: bu numarada (pasif dahil) kart varsa yeni kart açılmaz, mevcut kart seçilmeli ya da aktife alınmalı.</summary>
    public async Task<UzdResult?> NewCustomerBlockAsync(string taxId, CancellationToken ct)
    {
        var cards = await backend.CardsWithNumberAsync(taxId, ct);
        if (cards.Count == 0) return null;
        var list = string.Join(", ", cards.Select(c => $"{c.Code} {c.Name}".Trim() + (c.Active ? "" : " (pasif)")));
        return StaffError(409, ErrorCodes.DuplicateCustomer, $"Bu numarada cari kartı zaten var: {list}. Yeni kart açmak yerine kartı seçin (pasifse önce aktife alın).");
    }

    /// <summary>
    /// Personel cari kartını seçer (aynı numarada birden çok kart / kod uyuşmazlığı). Kartın vergi / TC numarası satıştakiyle tutmalı;
    /// seçim saklanır ve kayıt yeniden değerlendirilir. Yalnız depoya yazar.
    /// </summary>
    public async Task<UzdResult> ChooseCustomerAsync(string invoiceId, string? code, string user, CancellationToken ct)
    {
        var chosen = code?.Trim() ?? "";
        if (chosen.Length is 0 or > 30 || !UzdContract.IsWin1254(chosen))
            return StaffError(400, ErrorCodes.ValidationError, "Cari kodu 1-30 karakter olmalı.");
        await _gate.WaitAsync(ct);
        try
        {
            var (error, tax, _) = PendingCustomer(invoiceId);
            if (error is not null) return error;
            var m = await backend.MatchCustomerAsync(new CustomerInfo { Code = chosen }, ct);
            if (!m.Success) return StaffError(422, m.ErrorCode ?? ErrorCodes.CustomerNotFound, m.Message ?? "Cari bulunamadı.");
            if (m.Customer!.TaxNumber?.Trim() != tax && m.Customer.TcNumber?.Trim() != tax)
                return StaffError(422, ErrorCodes.CustomerMismatch, $"{m.Customer.Code} kartının vergi / TC numarası satıştakiyle uyuşmuyor.");
            store.SatChooseCustomer(invoiceId, m.Customer.Code.Trim(), user, Now);
            return await ReevaluateLockedAsync(invoiceId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Satış cari seçimi başarısız: {ExternalId} ({Error})", invoiceId, ex.GetType().Name);
            return StaffError(503, ErrorCodes.WolvoxUnavailable, "WOLVOX ya da işlem kaydı şu an erişilemiyor; biraz sonra yeniden deneyin.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Cari bekleyen kaydı yeniden değerlendirir (kart açıldıktan / aktife alındıktan sonra). Yalnız depoya yazar.</summary>
    public async Task<UzdResult> RecheckAsync(string invoiceId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var (error, _, _) = PendingCustomer(invoiceId);
            return error ?? await ReevaluateLockedAsync(invoiceId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Satış cari kontrolü başarısız: {ExternalId} ({Error})", invoiceId, ex.GetType().Name);
            return StaffError(503, ErrorCodes.WolvoxUnavailable, "WOLVOX ya da işlem kaydı şu an erişilemiyor; biraz sonra yeniden deneyin.");
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Kilit tutulurken: cari bekleyen kaydı yeniden değerlendirir; geçici erişim sorununda cari bekler durumda kalır.</summary>
    private async Task<UzdResult> ReevaluateLockedAsync(string invoiceId, CancellationToken ct)
    {
        var r = store.SatGet(invoiceId)!;
        var (body, _) = SaleContract.Parse(r.Core.BodyJson);
        store.SatBeginIntake(invoiceId, r.Source, r.BaseId, r.Revision, r.Core.BodyHash, r.Core.BodyJson, Now);
        var result = await EvaluateAsync(body!, r.ChosenCustomerCode, new List<string>(), null, ct);
        if (result.Status == 503) store.SatFailIntake(invoiceId, UzdErrors.CustomerPendingMarker, r.Core.IntakeErrors, Now);
        var after = store.SatGet(invoiceId)!;
        if (result.Status is 200 or 201) return new UzdResult(200, Row(after));
        // Personel arayüzü hatayı error_code / errors biçiminde okur (ürün kapısının error nesnesi değil)
        var a = after.Core;
        return result.Status == 503
            ? StaffError(503, SaleErrors.Unavailable, "WOLVOX ya da işlem kaydı şu an erişilemiyor; kayıt cari bekler durumda kaldı.")
            : StaffError(result.Status, a.IntakeErrorCode ?? ErrorCodes.ValidationError,
                a.IntakeErrors is { Count: > 0 } e ? e.ToArray() : new[] { "Kayıt yeniden değerlendirilemedi." });
    }

    public async Task<UzdResult> RejectAsync(string invoiceId, string? reason, string user, CancellationToken ct)
    {
        var text = reason?.Trim() ?? "";
        if (text.Length is < 3 or > 500 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r')))
            return StaffError(400, ErrorCodes.ValidationError, "Ret gerekçesi 3-500 karakter olmalı.");
        await _gate.WaitAsync(ct);
        try
        {
            var r = store.SatGet(invoiceId);
            if (r is null) return StaffError(404, ErrorCodes.NotFound, "Kayıt bulunamadı.");
            var s = backend.Record(invoiceId);
            var view = UzdStatus.Derive(r.Core, s, Now);
            if (!CanReject(r.Core, s, view) || !store.SatReject(invoiceId, user, text, Now))
                return StaffError(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt reddedilemez (durum: {StatusOf(view)}).");
            store.Audit(Guid.NewGuid().ToString("N"), invoiceId, "sat_reject", "REJECTED");
            return new UzdResult(200, new { ok = true, id = invoiceId, state = UzdStates.Rejected });
        }
        finally
        {
            _gate.Release();
        }
    }

    // ---------------- ürün eşlemesi ----------------

    public UzdResult Products(string user) => new(200, new
    {
        can_edit = IsAdmin(user),
        items = store.SatMaps().Select(m => new { product_code = m.ProductCode, stock_code = m.StockCode, by = m.By, at = m.At }).ToList(),
    });

    /// <summary>Ürün kodu → stok kartı eşlemesi (yalnız SALES_ADMINS). Stok kartı aktif ve KDV oranı desteklenen olmalı. Yalnız depoya yazar.</summary>
    public async Task<UzdResult> SetProductAsync(string? productCode, string? stockCode, string user, CancellationToken ct)
    {
        if (!IsAdmin(user)) return StaffError(403, "FORBIDDEN", "Ürün eşlemesini yalnız yetkili kullanıcılar değiştirebilir (SALES_ADMINS).");
        var product = productCode?.Trim() ?? "";
        var stock = stockCode?.Trim() ?? "";
        if (!SaleContract.IsProductCode(product)) return StaffError(400, ErrorCodes.ValidationError, "Ürün kodu geçersiz (harf, rakam, . _ -; en fazla 64).");
        if (stock.Length is 0 or > 50 || !UzdContract.IsWin1254(stock)) return StaffError(400, ErrorCodes.ValidationError, "Stok kodu 1-50 karakter olmalı.");
        try
        {
            var card = await backend.StockAsync(stock, ct);
            if (card is null || !card.Active) return StaffError(422, ErrorCodes.StockNotFound, $"Stok kartı bulunamadı ya da pasif: {stock}");
            if (card.VatRate is not { } vat || !options.AllowedVatRates.Contains(vat))
                return StaffError(422, ErrorCodes.ValidationError, $"Stok kartının KDV oranı desteklenmiyor: {card.VatRate?.ToString(CultureInfo.InvariantCulture) ?? "boş"}");
            store.SatSetMap(product, stock, user, Now);
            return new UzdResult(200, new { ok = true, product_code = product, stock_code = stock, stock_name = card.Name, vat_rate = vat });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Ürün eşlemesi: stok kartı okunamadı ({Error})", ex.GetType().Name);
            return StaffError(503, ErrorCodes.WolvoxUnavailable, "WOLVOX şu an erişilemiyor; biraz sonra yeniden deneyin.");
        }
    }

    public UzdResult RemoveProduct(string? productCode, string user)
    {
        if (!IsAdmin(user)) return StaffError(403, "FORBIDDEN", "Ürün eşlemesini yalnız yetkili kullanıcılar değiştirebilir (SALES_ADMINS).");
        return store.SatRemoveMap(productCode?.Trim() ?? "")
            ? new UzdResult(200, new { ok = true })
            : StaffError(404, ErrorCodes.NotFound, "Eşleme bulunamadı.");
    }
}
