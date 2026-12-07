using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>Panel faturalarına Mila'nın eklediği ayarlar (şirket başına): hizmet stok kartı ve KDV oranı. Eksikse alım açık hatayla durur.</summary>
public sealed record UzdSettings(string? StockCode, decimal? VatRate)
{
    public const string StockCodeKey = "PARTNER_UZD_STOCK_CODE";
    public const string VatRateKey = "PARTNER_UZD_VAT_RATE";

    public static UzdSettings FromEnv(IReadOnlyDictionary<string, string> env) => new(
        env.GetValueOrDefault(StockCodeKey)?.Trim() is { Length: > 0 } c ? c : null,
        decimal.TryParse(env.GetValueOrDefault(VatRateKey)?.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var v) ? v : null);
}

/// <summary>HTTP durum kodu + JSON gövdesi.</summary>
public sealed record UzdResult(int Status, object Body);

/// <summary>
/// Uzaktan Destek paneli iş mantığı: taslak alma, durum okuma, Mila'da onay / ret. Şirket başına TEK örnek (kilit ortak).
/// WOLVOX'a yazan tek yol mevcut onay akışıdır (<see cref="InvoiceApiService.ApproveAsync"/>); burada başka yazım yoktur.
/// </summary>
public sealed class UzdService(SubmissionStore store, IUzdBackend backend, UzdSettings settings, IntegrationOptions options,
    ILogger<UzdService> log, Func<DateTimeOffset>? clock = null)
{
    public const int MaxStatusIds = 200;
    public const int MaxEdmQueriesPerCall = 25;
    public static readonly TimeSpan EdmFreshFor = TimeSpan.FromMinutes(15);
    public static readonly TimeSpan ForcedRefreshInterval = TimeSpan.FromSeconds(30);

    // Sık yoklama (panel durum sorgusu, Mila ekranlarının otomatik yenilemesi) WOLVOX ve EDM'yi yormasın
    public static readonly TimeSpan WolvoxPollInterval = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan EdmRetryAfterFailure = TimeSpan.FromSeconds(60);

    /// <summary>Yeni onaylanıp EDM'den gönderilmesi beklenen fatura daha sık sorulur; <see cref="AwaitingSendWindow"/> sonrası normal aralık.</summary>
    public static readonly TimeSpan EdmFreshForAwaitingSend = TimeSpan.FromMinutes(2);
    public static readonly TimeSpan AwaitingSendWindow = TimeSpan.FromHours(24);

    /// <summary>Alım, onay ve ret sırayla işlenir: aynı dönemde yarışan iki gönderim ya da kapanırken onaylanan kayıt olmasın.</summary>
    private readonly SemaphoreSlim _gate = new(1, 1);

    private readonly SemaphoreSlim _autoRefresh = new(1, 1);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _wolvoxTriedAt = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, DateTimeOffset> _edmFailedAt = new(StringComparer.Ordinal);

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.Now;

    /// <summary>Panel bu şirkete bağlı mı (arayüzde "Uzaktan Destek" sayfası yalnız o zaman görünür).</summary>
    public bool PanelConnected { get; init; }

    /// <summary>Bu servisin şirketi; panele "company" alanıyla döner.</summary>
    public string? CompanyCode { get; init; }

    /// <summary>Hizmet stok kartı ve KDV tanımlı mı (şirket listesindeki "ready").</summary>
    public bool Ready => settings.StockCode is not null && settings.VatRate is { } v && options.AllowedVatRates.Contains(v);

    /// <summary>Bu şirketin deposunda kayıt var mı (dış sorgu yapmaz).</summary>
    public bool Holds(string externalId) => store.UzdGet(externalId) is not null;

    /// <summary>Menü rozeti: onay bekleyen sayısı (WOLVOX / EDM sorulmaz).</summary>
    public UzdResult Summary() => new(200, new
    {
        pending = store.UzdList(500).Count(p => Waiting(UzdStatus.Derive(p, backend.Record(p.ExternalId), Now))),
    });

    /// <summary>
    /// Mila ekranlarının otomatik yenilemesi: bekleyen sayısı ve görünen bilginin damgası (damga değişince ekran yeniden okur).
    /// Sonucu hâlâ değişebilecek faturalar için WOLVOX/EDM'yi aralıklı tazeler; aynı anda tek tazeleme çalışır.
    /// </summary>
    public async Task<UzdResult> ChangesAsync(CancellationToken ct)
    {
        if (await _autoRefresh.WaitAsync(0, ct))
        {
            try
            {
                var live = store.UzdList(500).Where(p =>
                {
                    var view = UzdStatus.Derive(p, backend.Record(p.ExternalId), Now);
                    return view.State != UzdStates.Invoiced && !view.Releasable;
                }).ToList();
                await RefreshAsync(live, forceEdm: false, ct, onlyStaleEdm: true, throttle: true);
            }
            finally
            {
                _autoRefresh.Release();
            }
        }
        var pending = 0;
        var rows = store.UzdList(500).Select(p =>
        {
            var s = backend.Record(p.ExternalId);
            var view = UzdStatus.Derive(p, s, Now);
            if (Waiting(view)) pending++;
            return new
            {
                p.ExternalId, p.BodyHash, version = store.UzdAdjustmentOf(p.ExternalId)?.Version, view.State, view.Releasable,
                view.OfficialNo, view.WolvoxState, view.EdmState, view.Alerts, p.NetKurus, p.GrossKurus, p.CustomerName, p.ApprovalError,
                rejected = p.RejectedAt, closed = p.ClosedAt, invoice = p.InvoiceGrossKurus, status = s?.Status.ToString(),
                wolvox_no = s?.WolvoxInvoiceNo,
            };
        }).ToList();
        var stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(InvoiceJson.Serialize(rows))));
        return new UzdResult(200, new { pending, stamp });
    }

    /// <summary>Mila'da personelin işlem yapmasını bekleyen: onay ya da cari açma.</summary>
    private static bool Waiting(UzdView view) => view.State == UzdStates.PendingApproval || view.CustomerPending;

    private static UzdResult Error(int status, string code, params string[] errors) =>
        new(status, new { error_code = code, errors });

    private static UzdResult Error(int status, string code, IReadOnlyList<string> errors) =>
        new(status, new { error_code = code, errors });

    // ---------------- taslak alma ----------------

    /// <param name="otherCompanies">Panel birden çok şirkete bağlıyken (<see cref="UzdHub"/>): diğer şirketlerde dönem koruması.
    /// Engel varsa kayıt açılmaz; dönen "kapat" işlemi yeni revizyon kabul edilince çalışır.</param>
    public async Task<UzdResult> SubmitAsync(UzdRequest request, CancellationToken ct,
        Func<CancellationToken, Task<(UzdResult? Block, Action? Close)>>? otherCompanies = null)
    {
        var identity = UzdContract.IdentityProblems(request);
        if (identity.Count > 0) return Error(400, ErrorCodes.ValidationError, identity);

        await _gate.WaitAsync(ct);
        try
        {
            var id = request.ExternalId;
            var hash = UzdContract.BodyHash(request);
            var existing = store.UzdGet(id);
            if (existing is not null && !CanReevaluate(existing))
                return existing.BodyHash == hash
                    ? Accepted(existing, replayed: true)
                    : Error(409, ErrorCodes.DuplicateRequest, "Bu kimlik farklı içerikle daha önce alındı.");

            // Dönem koruması (kayıt açılmadan): aynı firma-dönem-sırada serbest olmayan başka kayıt varsa yeni revizyon alınmaz
            var (blocked, releasable) = await CheckPeriodAsync(request, ct);
            if (blocked is not null) return blocked;
            Action? closeElsewhere = null;
            if (otherCompanies is not null)
            {
                var (block, close) = await otherCompanies(ct);
                if (block is not null) return block;
                closeElsewhere = close;
            }

            // İş doğrulamasından ÖNCE kaydet: süren alım durum sorgusunda görünsün
            store.UzdBeginIntake(request, hash, InvoiceJson.Serialize(request), Now);
            return await EvaluateAsync(request, releasable, closeElsewhere, ct);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Dönem koruması: bu şirkette aynı firma-dönem-sırada serbest olmayan başka kayıt varsa engel döner; serbest kayıtlar yeni
    /// revizyon kabul edilince <see cref="CloseReleased"/> ile kapatılmak üzere listelenir.
    /// </summary>
    public async Task<(UzdResult? Block, List<string> Releasable)> CheckPeriodAsync(UzdRequest request, CancellationToken ct)
    {
        var others = store.UzdSamePeriod(request.Period, request.PanelCustomerId, request.Sequence)
            .Where(o => o.ExternalId != request.ExternalId && o.ClosedAt is null).ToList();
        var unchecked_ = await RefreshAsync(others, forceEdm: true, ct);
        var releasable = new List<string>();
        var where = CompanyCode is null ? "" : $", şirket {CompanyCode}";
        foreach (var other in others)
        {
            var current = store.UzdGet(other.ExternalId)!;
            var view = UzdStatus.Derive(current, backend.Record(current.ExternalId), Now);
            if (view.Releasable) { releasable.Add(current.ExternalId); continue; }
            return (unchecked_.Contains(current.ExternalId)
                ? Error(503, ErrorCodes.WolvoxUnavailable, $"Önceki gönderimin WOLVOX/EDM durumu şu an sorulamıyor ({current.ExternalId}{where}); biraz sonra yeniden deneyin.")
                : Error(409, UzdErrors.PeriodAlreadyActive,
                    $"Bu dönem için açık bir gönderim var: {current.ExternalId} ({(view.CustomerPending ? "cari açılması bekleniyor" : view.State)}{where})."), releasable);
        }
        return (null, releasable);
    }

    public void CloseReleased(IReadOnlyCollection<string> externalIds) => store.UzdClose(externalIds, Now);

    /// <summary>Yalnız alım aşamasında kalmış (başarısız ya da yarıda), kapatılmamış, reddedilmemiş, onayı hiç denenmemiş kayıt yeniden değerlendirilir.</summary>
    private bool CanReevaluate(UzdRecord p) =>
        p.ClosedAt is null && p.RejectedAt is null && p.ApprovalStartedAt is null && backend.Record(p.ExternalId)?.WolvoxInvoiceId is null
        && (p.Intake == "failed" || (p.Intake == "processing" && Now - p.IntakeStartedAt > UzdContract.IntakeStaleAfter));

    private async Task<UzdResult> EvaluateAsync(UzdRequest request, List<string> releasable, Action? closeElsewhere, CancellationToken ct)
    {
        var id = request.ExternalId;
        UzdResult Fail(int status, string code, IReadOnlyList<string> errors)
        {
            store.UzdFailIntake(id, code, errors, Now);
            return Error(status, code, errors);
        }
        UzdResult Fail1(int status, string code, string message) => Fail(status, code, new[] { message });

        try
        {
            var (code, problems) = UzdContract.BusinessProblems(request);
            if (code is not null) return Fail(422, code, problems);

            if (settings.StockCode is null || settings.VatRate is not { } vat || !options.AllowedVatRates.Contains(vat))
                return Fail1(422, UzdErrors.PartnerNotConfigured,
                    $"Mila'da {UzdSettings.StockCodeKey} / {UzdSettings.VatRateKey} tanımlı değil ya da KDV oranı desteklenmiyor.");

            var (match, failure) = await MatchAsync(request, ct);
            if (failure is { Code: ErrorCodes.CustomerNotFound } && string.IsNullOrWhiteSpace(request.Customer.WolvoxCode))
            {
                if (await NewCustomerBlockAsync(request, ct) is { } block) return Fail(422, block.Code, block.Errors);
                var wait = new[] { "Bu firmanın WOLVOX'ta cari kartı yok; Mila'da cari açılması bekleniyor." };
                store.UzdFailIntake(id, UzdErrors.CustomerPendingMarker, wait, Now);
                return new UzdResult(422, new { error_code = ErrorCodes.CustomerNotFound, errors = wait, customer_pending = true });
            }
            if (failure is not null) return Fail1(failure.Value.Status, failure.Value.Code, failure.Value.Message);

            var facts = await backend.CustomerFactsAsync(match!.Id, ct);
            if (CustomerRuleProblem(facts) is { } rule) return Fail1(422, ErrorCodes.DocumentTypeMismatch, rule);

            var stock = await backend.StockAsync(settings.StockCode, ct);
            if (stock is null || !stock.Active)
                return Fail1(422, ErrorCodes.StockNotFound, $"Hizmet stok kartı bulunamadı ya da pasif: {settings.StockCode}");

            var invoice = UzdContract.ToInvoice(request, settings.StockCode, stock.Unit is { Length: > 0 } u ? u.Trim() : "ADET", vat,
                string.IsNullOrWhiteSpace(request.Customer.WolvoxCode) ? null : request.Customer.WolvoxCode!.Trim());
            var record = backend.Record(id);
            var revise = record is not null && record.WolvoxInvoiceId is null && record.Status != InvoiceStatus.Failed;
            var result = await backend.SubmitAsync(invoice, revise, ct);
            if (result.ErrorCode is { } error)
            {
                var status = error is ErrorCodes.WolvoxUnavailable or ErrorCodes.DbUnavailable ? 503
                    : error is ErrorCodes.DuplicateRequest or ErrorCodes.RevisionNotAllowed or ErrorCodes.DuplicateCustomer ? 409 : 422;
                return Fail(status, error, result.Errors);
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

            if (releasable.Count > 0) store.UzdClose(releasable, Now);
            closeElsewhere?.Invoke();
            store.UzdAcceptIntake(id, facts.Code, facts.Name, facts.CurrencySymbol, request.NetTotalKurus, UzdContract.Kurus(calc.VatTotal),
                UzdContract.Kurus(calc.GrandTotal), vat, warnings,
                request.Lines.Select((l, i) => new UzdLineMap(l.TicketNo, i + 1, null)).ToList(), Now);
            store.Audit(result.RequestId, id, "uzd_intake", "ACCEPTED");
            return Accepted(store.UzdGet(id)!, replayed: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Panel alımı başarısız: {ExternalId} ({Error})", id, ex.GetType().Name);
            return Fail1(503, ErrorCodes.WolvoxUnavailable, "WOLVOX ya da işlem kaydı şu an erişilemiyor; aynı isteği biraz sonra yeniden gönderin.");
        }
    }

    private async Task<(CustomerRecord? Customer, (int Status, string Code, string Message)? Failure)> MatchAsync(UzdRequest request,
        CancellationToken ct)
    {
        var tax = request.Customer.TaxId.Trim();
        var code = request.Customer.WolvoxCode?.Trim();
        var info = !string.IsNullOrEmpty(code) ? new CustomerInfo { Code = code }
            : tax.Length == 10 ? new CustomerInfo { TaxNumber = tax } : new CustomerInfo { TcNumber = tax };
        var m = await backend.MatchCustomerAsync(info, ct);
        if (!m.Success)
        {
            var error = m.ErrorCode ?? ErrorCodes.CustomerNotFound;
            var message = m.Message ?? "Cari eşleşmedi.";
            if (error == ErrorCodes.DuplicateCustomer)
                message += " Panelde firma sayfasından doğru kartı seçip yeniden gönderin ya da kullanılmayan kartı pasife alın.";
            return (null, (error == ErrorCodes.DuplicateCustomer ? 409 : 422, error, message));
        }
        // Kodla eşleşmede vergi numarası da tutmalı (TCKN bazı şahıs carilerinde VERGI_NO alanında)
        var c = m.Customer!;
        if (c.TaxNumber?.Trim() != tax && c.TcNumber?.Trim() != tax)
            return (null, (422, ErrorCodes.CustomerMismatch, "Bulunan carinin vergi / TC numarası panelden gelenle uyuşmuyor."));
        return (c, null);
    }

    /// <summary>"Cari bulunamadı" derken yeni kart açılabilir mi: numarada (pasif dahil) kart olmamalı.</summary>
    private async Task<(string Code, IReadOnlyList<string> Errors)?> NewCustomerBlockAsync(UzdRequest request, CancellationToken ct)
    {
        var cards = await backend.CardsWithNumberAsync(request.Customer.TaxId.Trim(), ct);
        if (cards.Count == 0) return null;
        var list = string.Join(", ", cards.Select(c => $"{c.Code} {c.Name}".Trim() + (c.Active ? "" : " (pasif)")));
        return cards.All(c => !c.Active)
            ? (UzdErrors.CustomerPassive, new[] { $"Bu numarada pasif cari kartı var: {list}. Yeni kart açılmaz; kartı Mila'da aktife alıp yeniden gönderin." })
            : (ErrorCodes.CustomerMismatch, new[] { $"Bu numarada cari kartı var ama eşleşmiyor: {list}. Kartın vergi / TC numarasını WOLVOX'ta kontrol edin." });
    }

    /// <summary>
    /// İlk sürümde desteklenmeyen cariler (açık hata): dolar dışı döviz takipli ve kamu kurumu. Dolar takipli cari desteklenir
    /// (fatura TL, kur onayda zorunlu; kullanıcı kararı 2026-11-27).
    /// </summary>
    private static string? CustomerRuleProblem(UzdCustomerFacts facts) =>
        facts.CurrencySymbol is { } s && s != "$" ? $"Döviz takipli cari ({s}) ilk sürümde desteklenmiyor; faturayı Kolay Fatura'dan kesin."
        : facts.PublicInstitution ? "Kamu kurumu carisi ilk sürümde desteklenmiyor; faturayı Kolay Fatura'dan kesin."
        : null;

    private UzdResult Accepted(UzdRecord p, bool replayed)
    {
        var view = UzdStatus.Derive(p, backend.Record(p.ExternalId), Now);
        return new UzdResult(replayed ? 200 : 202, new
        {
            external_id = p.ExternalId,
            company = CompanyCode,
            replayed,
            state = view.State,
            customer = p.CustomerCode is null ? null : new { wolvox_code = p.CustomerCode, name = p.CustomerName },
            totals = p.GrossKurus is null ? null : new { net_kurus = p.NetKurus, vat_kurus = p.VatKurus, gross_kurus = p.GrossKurus, vat_rate = p.VatRate },
            warnings = p.Warnings,
            adjustment = PanelAdjustment(p),
        });
    }

    // ---------------- durum ----------------

    public static UzdResult? StatusRequestProblem(IReadOnlyList<string>? externalIds) =>
        externalIds is null || externalIds.Count is 0 or > MaxStatusIds
            || externalIds.Any(i => string.IsNullOrWhiteSpace(i) || i.Length > 64)
            ? Error(400, ErrorCodes.ValidationError, $"external_ids: 1-{MaxStatusIds} kimlik olmalı.")
            : null;

    /// <summary>Kimlik başına durum öğesi (gerekirse WOLVOX/EDM görünümünü tazeler).</summary>
    public async Task<IReadOnlyDictionary<string, object>> StatusItemsAsync(IReadOnlyList<string> externalIds, bool refresh, CancellationToken ct)
    {
        var distinct = externalIds.Distinct(StringComparer.Ordinal).ToList();
        var found = distinct.Select(store.UzdGet).OfType<UzdRecord>().ToList();
        await RefreshAsync(found, refresh, ct, onlyStaleEdm: true, throttle: !refresh);
        return distinct.ToDictionary(i => i, Item, StringComparer.Ordinal);
    }

    public async Task<UzdResult> StatusAsync(IReadOnlyList<string>? externalIds, bool refresh, CancellationToken ct)
    {
        if (StatusRequestProblem(externalIds) is { } problem) return problem;
        try
        {
            var items = await StatusItemsAsync(externalIds!, refresh, ct);
            return new UzdResult(200, new { items = externalIds!.Select(i => items[i]).ToList() });
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            log.LogError("Panel durum sorgusu: işlem kaydı okunamadı ({Error})", ex.GetType().Name);
            return Error(503, ErrorCodes.DbUnavailable, "İşlem kaydı okunamadı.");
        }
    }

    /// <summary>
    /// Yazılmış kayıtların WOLVOX ve EDM görünümünü tazeler (salt okunur). WOLVOX her çağrıda (sık yoklamada,
    /// <paramref name="throttle"/>, kayıt başına <see cref="WolvoxPollInterval"/>); EDM yalnız yaşı dolduysa (ya da zorlandıysa,
    /// kayıt başına 30 sn'de bir). Zorlanmayan sorguda EDM hatası <see cref="EdmRetryAfterFailure"/> dolmadan yeniden denenmez.
    /// Dönen: bu çağrıda sorulamayan kayıtlar.
    /// </summary>
    private async Task<HashSet<string>> RefreshAsync(IReadOnlyList<UzdRecord> records, bool forceEdm, CancellationToken ct,
        bool onlyStaleEdm = false, bool throttle = false)
    {
        var failed = new HashSet<string>(StringComparer.Ordinal);
        var written = records.Select(p => (Record: p, Submission: backend.Record(p.ExternalId)))
            .Where(x => x.Submission?.WolvoxInvoiceId is not null).ToList();
        if (written.Count == 0) return failed;

        var read = !throttle ? written
            : written.Where(x => !_wolvoxTriedAt.TryGetValue(x.Record.ExternalId, out var at) || Now - at >= WolvoxPollInterval).ToList();
        if (read.Count > 0)
        {
            foreach (var (p, _) in read) _wolvoxTriedAt[p.ExternalId] = Now;
            try
            {
                var states = await backend.ReadInvoicesAsync(read.Select(x => x.Submission!.WolvoxInvoiceId!.Value).ToList(), ct);
                foreach (var (p, s) in read)
                {
                    var d = states.GetValueOrDefault(s!.WolvoxInvoiceId!.Value);
                    var state = d is null || d.State.Deleted ? UzdWolvox.Deleted : d.State.Cancelled ? UzdWolvox.Cancelled : UzdWolvox.Present;
                    store.UzdSetWolvox(p.ExternalId, state, d?.State.EInvoiceNo, NormalizeGuid(d?.State.EInvoiceGuid), d?.Date,
                        d?.NetTl is { } n ? UzdContract.Kurus(n) : null, d?.GrossTl is { } g ? UzdContract.Kurus(g) : null, false, Now);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Panel durum sorgusu: WOLVOX okunamadı ({Error})", ex.GetType().Name);
                foreach (var (p, _) in read)
                {
                    store.UzdSetWolvox(p.ExternalId, null, null, null, null, null, null, true, Now);
                    failed.Add(p.ExternalId);
                }
            }
            await RefreshPaymentsAsync(read, ct);
        }

        var due = new List<(string ExternalId, string Uuid, DateTimeOffset? Checked)>();
        foreach (var (p, s) in written)
        {
            var current = store.UzdGet(p.ExternalId)!;
            var uuid = NormalizeGuid(s!.EdmUuid) ?? current.WolvoxEInvoiceGuid;
            if (uuid is null) continue;
            var age = current.EdmCheckedAt is { } at ? Now - at : TimeSpan.MaxValue;
            var needed = forceEdm ? age >= ForcedRefreshInterval : !onlyStaleEdm || age >= FreshFor(current, s);
            if (!forceEdm && _edmFailedAt.TryGetValue(p.ExternalId, out var failedAt) && Now - failedAt < EdmRetryAfterFailure)
                needed = false;
            if (needed) due.Add((p.ExternalId, uuid, current.EdmCheckedAt));
        }
        if (due.Count > 0)
        {
            var batch = due.OrderBy(d => d.Checked ?? DateTimeOffset.MinValue).Take(MaxEdmQueriesPerCall).ToList();
            var statuses = await backend.EdmStatusesAsync(batch.Select(d => d.Uuid).Distinct().ToList(), ct);
            foreach (var d in batch)
            {
                if (statuses.TryGetValue(d.Uuid, out var list))
                {
                    _edmFailedAt.TryRemove(d.ExternalId, out _);
                    store.UzdSetEdm(d.ExternalId, UzdEdm.Classify(list), list.Count == 0 ? null : string.Join("; ", list), false, Now);
                }
                else
                {
                    _edmFailedAt[d.ExternalId] = Now;
                    store.UzdSetEdm(d.ExternalId, null, null, true, Now);
                    failed.Add(d.ExternalId);
                }
            }
        }

        foreach (var (p, s) in written)
        {
            var view = UzdStatus.Derive(store.UzdGet(p.ExternalId)!, s, Now);
            if (view.OfficialNo is { } no) store.UzdSetFirstOfficialNo(p.ExternalId, no);
        }
        return failed;
    }

    /// <summary>
    /// Ödeme durumu (salt okunur). Okunamazsa son bilinen değer korunur ve "check_failed" işaretlenir; durum sorgusu bundan etkilenmez
    /// (dönem koruması ödemeye bakmaz).
    /// </summary>
    private async Task RefreshPaymentsAsync(IReadOnlyList<(UzdRecord Record, SubmissionRecord? Submission)> read, CancellationToken ct)
    {
        try
        {
            var ledgers = await backend.ReadLedgersAsync(read.Select(x => x.Submission!.WolvoxInvoiceId!.Value).ToList(), ct);
            foreach (var (p, s) in read)
            {
                var id = s!.WolvoxInvoiceId!.Value;
                store.UzdSetPayment(p.ExternalId,
                    ledgers.TryGetValue(id, out var ledger) ? UzdPaymentCalculator.Calculate(id, ledger) : UzdPayment.Unknown, Now);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Panel durum sorgusu: ödeme durumu okunamadı ({Error})", ex.GetType().Name);
            foreach (var (p, _) in read) store.UzdSetPayment(p.ExternalId, null, Now);
        }
    }

    /// <summary>Panele bildirilen ödeme durumu: yazılmamış faturada null, WOLVOX'ta silinmiş / iptal faturada "not_applicable".</summary>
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

    private TimeSpan FreshFor(UzdRecord p, SubmissionRecord? s) =>
        p.ApprovalStartedAt is { } at && Now - at < AwaitingSendWindow
        && UzdStatus.Derive(p, s, Now).State is UzdStates.NumberedNotSent or UzdStates.WrittenNoNumber
            ? EdmFreshForAwaitingSend : EdmFreshFor;

    private static string? NormalizeGuid(string? value) =>
        Guid.TryParse(value?.Trim().Trim('{', '}'), out var g) ? g.ToString().ToUpperInvariant() : null;

    private object Item(string externalId)
    {
        var p = store.UzdGet(externalId);
        if (p is null) return new { external_id = externalId, found = false };
        var s = backend.Record(externalId);
        var view = UzdStatus.Derive(p, s, Now);
        var written = s?.WolvoxInvoiceId is not null;
        return new
        {
            external_id = externalId,
            company = CompanyCode,
            found = true,
            state = view.State,
            releasable = view.Releasable,
            customer_pending = view.CustomerPending,
            rejection = p.RejectedAt is { } at ? new { reason = p.RejectReason, at = at.ToLocalTime() } : null,
            error = ErrorOf(p, view),
            invoice = !written ? null : new
            {
                official_no = view.OfficialNo, date = p.InvoiceDate, net_kurus = p.InvoiceNetKurus, gross_kurus = p.InvoiceGrossKurus,
            },
            wolvox = new { state = view.WolvoxState, checked_at = p.WolvoxCheckedAt?.ToLocalTime(), check_failed = written && p.WolvoxCheckFailed },
            edm = new
            {
                state = view.EdmState, raw_status = view.EdmState == UzdEdm.None ? null : p.EdmRaw,
                checked_at = p.EdmCheckedAt?.ToLocalTime(), check_failed = written && p.EdmCheckFailed,
            },
            alerts = view.Alerts,
            adjustment = PanelAdjustment(p),
            payment = PaymentOf(p, view, written),
        };
    }

    /// <summary>Panele bildirilen kalem düzenlemesi (açıklama ve kullanıcı adı gönderilmez). Panelden geldiği gibiyse null.</summary>
    private object? PanelAdjustment(UzdRecord p)
    {
        var (adjustment, body, lines) = EffectiveLines(p);
        if (adjustment is null || body is null || UzdContract.SameAsOriginal(body, lines)) return null;
        // lines[].ticket_nos ile removed birlikte gönderilen her talebi tam bir kez kapsar; sum(lines.amount_kurus) = net_kurus
        return new
        {
            version = adjustment.Version,
            panel_net_kurus = body.NetTotalKurus,
            net_kurus = p.NetKurus,
            reason = adjustment.Reason,
            at = adjustment.At.ToLocalTime(),
            lines = lines.Select(l => new { ticket_nos = l.TicketNos, amount_kurus = l.AmountKurus }).ToList(),
            removed = UzdContract.RemovedTickets(body, lines).Select(t => new { ticket_no = t, reason = adjustment.Reason }).ToList(),
        };
    }

    /// <summary>Faturaya gidecek kalemler: Mila'da düzenlendiyse onlar, yoksa panelin gönderdikleri.</summary>
    private (UzdAdjustment? Adjustment, UzdRequest? Body, IReadOnlyList<UzdEditLine> Lines) EffectiveLines(UzdRecord p)
    {
        var adjustment = store.UzdAdjustmentOf(p.ExternalId);
        var (body, _) = UzdContract.Parse(p.BodyJson);
        IReadOnlyList<UzdEditLine> lines = adjustment is not null ? UzdContract.ReadLines(adjustment.LinesJson)
            : body is not null ? UzdContract.OriginalLines(body) : new List<UzdEditLine>();
        return (adjustment, body, lines);
    }

    private static object? ErrorOf(UzdRecord p, UzdView view) =>
        view.State != UzdStates.Failed ? null
        : view.FailureStage == UzdStatus.StageWrite
            ? new { error_code = ErrorCodes.WolvoxUnavailable, errors = (IReadOnlyList<string>)new[] { p.ApprovalError ?? "WOLVOX yazımı başarısız." } }
            : new
            {
                error_code = p.IntakeErrorCode == UzdErrors.CustomerPendingMarker ? ErrorCodes.CustomerNotFound
                    : p.IntakeErrorCode ?? ErrorCodes.WolvoxUnavailable,
                errors = p.IntakeErrors.Count > 0 ? p.IntakeErrors : new[] { "Alım yarıda kaldı." },
            };

    // ---------------- Mila'da onay / ret ----------------

    public async Task<UzdResult> ListAsync(int limit, CancellationToken ct)
    {
        var records = store.UzdList(Math.Clamp(limit, 1, 500));
        await RefreshAsync(records, forceEdm: false, ct, onlyStaleEdm: true);
        var items = records.Select(r => Summary(store.UzdGet(r.ExternalId)!)).ToList();
        return new UzdResult(200, new { source = UzdContract.Label, items });
    }

    public async Task<UzdResult> DetailAsync(string externalId, CancellationToken ct)
    {
        var p = store.UzdGet(externalId);
        if (p is null) return Error(404, ErrorCodes.NotFound, "Kayıt bulunamadı.");
        await RefreshAsync(new[] { p }, forceEdm: false, ct, onlyStaleEdm: true);
        p = store.UzdGet(externalId)!;
        var (adjustment, body, lines) = EffectiveLines(p);
        var lineIds = store.UzdLines(externalId).ToDictionary(l => l.TicketNo, l => l.WolvoxLineId);
        var dates = body?.Lines.ToDictionary(l => l.TicketNo, l => l.Date) ?? new();
        var adjusted = adjustment is not null && body is not null && !UzdContract.SameAsOriginal(body, lines);
        return new UzdResult(200, new
        {
            source = UzdContract.Label,
            record = Summary(p),
            customer_form = body is not null && UzdContract.IsCustomerPending(p) && p.ClosedAt is null && p.RejectedAt is null
                ? new { name = body.Customer.Name?.Trim(), tax_number = body.Customer.TaxId.Trim() } : null,
            content_hash = UzdContract.ContentHash(p.BodyHash, adjustment?.LinesJson),
            can_edit = CanEdit(p, UzdStatus.Derive(p, backend.Record(externalId), Now)),
            invoice_note = body is null ? null : UzdContract.InvoiceNote(body),
            lines = lines.Select(l => new
            {
                ticket_nos = l.TicketNos, date = l.TicketNos.Count == 1 ? dates.GetValueOrDefault(l.TicketNos[0]) : null,
                title = l.Title.Trim(), amount_kurus = l.AmountKurus,
                wolvox_line_id = lineIds.GetValueOrDefault(l.TicketNos[0]),
            }).ToList(),
            original_lines = body?.Lines.Select(l => new
            {
                ticket_no = l.TicketNo, date = l.Date, title = l.Title.Trim(), amount_kurus = l.AmountKurus,
            }).ToList(),
            adjustment = !adjusted ? null : new
            {
                panel_net_kurus = body!.NetTotalKurus,
                reason = adjustment!.Reason,
                by = adjustment.By,
                at = adjustment.At,
                removed_ticket_nos = UzdContract.RemovedTickets(body, lines),
            },
        });
    }

    /// <summary>Onay bekleyen / yazımı başarısız kayıt ya da cari bekleyen kayıt (yoksa dönem kilitli kalırdı).</summary>
    private static bool CanReject(UzdRecord p, SubmissionRecord? s, UzdView view) =>
        p.ClosedAt is null && p.RejectedAt is null && s?.WolvoxInvoiceId is null
        && (view.CustomerPending || (p.Intake == "accepted" && view.State is UzdStates.PendingApproval or UzdStates.Failed));

    private static bool CanEdit(UzdRecord p, UzdView view) =>
        p.ClosedAt is null && p.Intake == "accepted" && view.State == UzdStates.PendingApproval;

    /// <summary>
    /// Onaydan önce kalem düzenleme / birleştirme / çıkarma. Yalnız depoya yazar (WOLVOX'a dokunmaz); düzenlenen kalemler onayda
    /// fatura isteğine uygulanır. Toplam değişirse ya da talep çıkarılırsa gerekçe zorunlu.
    /// </summary>
    public async Task<UzdResult> EditLinesAsync(string externalId, string? contentHash, IReadOnlyList<UzdEditLine>? lines, string? reason,
        string user, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var p = store.UzdGet(externalId);
            if (p is null) return Error(404, ErrorCodes.NotFound, "Kayıt bulunamadı.");
            var view = UzdStatus.Derive(p, backend.Record(externalId), Now);
            if (!CanEdit(p, view))
                return Error(409, ErrorCodes.RevisionNotAllowed, $"Yalnız onay bekleyen taslağın kalemleri düzenlenebilir (durum: {view.State}).");
            var adjustment = store.UzdAdjustmentOf(externalId);
            if (!string.Equals(contentHash, UzdContract.ContentHash(p.BodyHash, adjustment?.LinesJson), StringComparison.Ordinal))
                return Error(409, "CONTENT_CHANGED", "Gönderim siz bakarken değişti; ayrıntıyı yeniden açın.");
            var (body, _) = UzdContract.Parse(p.BodyJson);
            if (body is null || p.VatRate is not { } vat) return Error(409, ErrorCodes.RevisionNotAllowed, "Saklanan gönderim okunamadı.");
            var problems = UzdContract.EditProblems(body, lines);
            if (problems.Count > 0) return Error(422, ErrorCodes.ValidationError, problems);

            var clean = lines!.Select(l => new UzdEditLine { TicketNos = l.TicketNos.ToList(), Title = l.Title.Trim(), AmountKurus = l.AmountKurus })
                .ToList();
            var changed = !UzdContract.SameAsOriginal(body, clean);
            var text = reason?.Trim() ?? "";
            var required = UzdContract.ReasonRequired(body, clean);
            if (text.Length > 500 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r')) || (required && text.Length < 3))
                return Error(422, ErrorCodes.ValidationError, required
                    ? "Toplam değişti ya da talep çıkarıldı: 3-500 karakterlik gerekçe girin."
                    : "Gerekçe en fazla 500 karakter olmalı.");

            var invoice = UzdContract.ToInvoice(body, settings.StockCode ?? "-", "ADET", vat, null);
            UzdContract.ApplyLines(invoice, clean);
            var calc = InvoiceCalculator.Calculate(invoice, InvoiceCalculator.DefaultPrecision, options.EBelge);
            var lineNos = body.Lines.ToDictionary(l => l.TicketNo, l => clean.FindIndex(c => c.TicketNos.Contains(l.TicketNo)) + 1);
            store.UzdSaveAdjustment(externalId, InvoiceJson.Serialize(clean), changed && text.Length > 0 ? text : null, user,
                clean.Sum(l => l.AmountKurus), UzdContract.Kurus(calc.VatTotal), UzdContract.Kurus(calc.GrandTotal), lineNos, Now);
            store.Audit(Guid.NewGuid().ToString("N"), externalId, "uzd_edit", changed ? "ADJUSTED" : "RESET");
            return new UzdResult(200, new { ok = true, external_id = externalId, adjusted = changed });
        }
        finally
        {
            _gate.Release();
        }
    }

    private object Summary(UzdRecord p)
    {
        var s = backend.Record(p.ExternalId);
        var view = UzdStatus.Derive(p, s, Now);
        var (adjustment, body, lines) = EffectiveLines(p);
        return new
        {
            adjusted = adjustment is not null && body is not null && !UzdContract.SameAsOriginal(body, lines),
            external_id = p.ExternalId,
            source_label = $"{UzdContract.Label} · {UzdContract.PeriodName(p.Period)}",
            period = p.Period,
            statement_no = body?.StatementNo,
            sequence = p.Sequence,
            revision = p.Revision,
            customer_code = p.CustomerCode,
            customer_name = p.CustomerName,
            panel_customer_name = body?.Customer.Name,
            panel_tax_id = body?.Customer.TaxId,
            line_count = lines.Count,
            net_kurus = p.NetKurus,
            vat_kurus = p.VatKurus,
            gross_kurus = p.GrossKurus,
            vat_rate = p.VatRate,
            currency = p.CurrencySymbol,
            rate_required = p.CurrencySymbol is not null,   // true: onayda exchange_rate zorunlu (öneri /rate ucunda)
            state = view.State,
            failure_stage = view.FailureStage,
            customer_pending = view.CustomerPending,
            can_approve = p.ClosedAt is null && p.Intake == "accepted"
                          && (view.State == UzdStates.PendingApproval || view.FailureStage == UzdStatus.StageWrite),
            can_reject = CanReject(p, s, view),
            closed = p.ClosedAt is not null,
            edm_state = view.EdmState,
            // EDM adımı yarıda kalmış fatura: mevcut "EDM'ye yeniden dene" (aynı ETTN; çift belge yok)
            can_retry_edm = s?.WolvoxInvoiceId is not null && s.Status == InvoiceStatus.EInvoicePending && s.EdmInvoiceNo is null,
            warnings = p.Warnings,
            error = ErrorOf(p, view),
            approval_error = p.ApprovalError,
            rejection = p.RejectedAt is { } at ? new { reason = p.RejectReason, by = p.RejectedBy, at } : null,
            wolvox_no = s?.WolvoxInvoiceNo,
            official_no = view.OfficialNo,
            alerts = view.Alerts,
            created_at = p.CreatedAt,
        };
    }

    /// <summary>
    /// Mila'da onay: kullanıcı gördüğü içeriğin özetini gönderir; mevcut onay akışı çalışır. Yazımı başarısız kayıt yalnız
    /// <paramref name="confirmNotInWolvox"/> ile (WOLVOX'ta fatura oluşmadığı elle kontrol edildi) yeniden denenir.
    /// </summary>
    public async Task<(UzdResult Result, InvoiceStatus? Status)> ApproveAsync(string externalId, string? contentHash, bool confirmNotInWolvox,
        decimal? exchangeRate, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var p = store.UzdGet(externalId);
            if (p is null) return (Error(404, ErrorCodes.NotFound, "Kayıt bulunamadı."), null);
            var view = UzdStatus.Derive(p, backend.Record(externalId), Now);
            var retry = view.FailureStage == UzdStatus.StageWrite;
            if (p.ClosedAt is not null || p.Intake != "accepted" || !(view.State == UzdStates.PendingApproval || retry))
                return (Error(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt onaylanamaz (durum: {view.State})."), null);
            var adjustment = store.UzdAdjustmentOf(externalId);
            if (!string.Equals(contentHash, UzdContract.ContentHash(p.BodyHash, adjustment?.LinesJson), StringComparison.Ordinal))
                return (Error(409, "CONTENT_CHANGED", "Gönderim siz bakarken değişti; ayrıntıyı yeniden açın."), null);
            if (retry && !confirmNotInWolvox)
                return (Error(409, "CONFIRM_REQUIRED",
                    "Önceki yazım başarısız. Yeniden denemeden önce WOLVOX'ta bu faturanın oluşmadığını kontrol edip onaylayın."), null);

            // Alımdan bu yana cari kartı değişmiş olabilir
            var (body, _) = UzdContract.Parse(p.BodyJson);
            if (body is null) return (Error(409, ErrorCodes.RevisionNotAllowed, "Saklanan gönderim okunamadı."), null);
            var (match, failure) = await MatchAsync(body, ct);
            if (failure is { } f) return (Error(422, f.Code, f.Message), null);
            var facts = await backend.CustomerFactsAsync(match!.Id, ct);
            if (CustomerRuleProblem(facts) is { } rule)
                return (Error(422, ErrorCodes.DocumentTypeMismatch, rule), null);

            // Dolar takipli cari: kur zorunlu (WOLVOX'un eski kuru sessizce yazılmasın); takipsiz caride kur kullanılmaz
            var rate = facts.CurrencySymbol is null ? null : exchangeRate;
            if (facts.CurrencySymbol is not null && rate is null)
                return (Error(422, "RATE_REQUIRED", $"Cari {facts.CurrencySymbol} takipli: onay için kur girin (1 {facts.CurrencySymbol} = ? TL)."), null);
            if (rate is { } r0 && (r0 <= 0 || r0 >= 10000 || decimal.Round(r0, 4) != r0))
                return (Error(422, ErrorCodes.ValidationError, "exchange_rate: 0'dan büyük, en fazla 4 ondalık olmalı."), null);

            // Kalem düzenlemesi bir kez yapıldıysa (geri alınmış olsa da) saklanan istek her onayda güncel kalemlerle yeniden kurulur
            var edited = adjustment is null ? null : UzdContract.ReadLines(adjustment.LinesJson);
            if (retry || rate is not null || edited is not null)
            {
                var again = await backend.PrepareApprovalAsync(externalId, rate, edited, ct);
                if (again is null || again.ErrorCode is not null)
                    return (Error(422, again?.ErrorCode ?? ErrorCodes.NotFound, again?.Errors.ToArray() ?? new[] { "Kayıt yeniden işlenemedi." }), null);
            }

            store.UzdMarkApprovalStarted(externalId, Now);
            var r = await backend.ApproveAsync(externalId, lines => store.UzdSetLineIds(externalId, lines), ct);
            store.UzdSetApprovalError(externalId, r.Errors.Count > 0 ? string.Join(" ", r.Errors) : null, Now);
            var after = UzdStatus.Derive(store.UzdGet(externalId)!, backend.Record(externalId), Now);
            return (new UzdResult(200, new
            {
                ok = r.ErrorCode is null && !r.DryRun,
                external_id = externalId,
                state = after.State,
                dry_run = r.DryRun,
                error_code = r.ErrorCode,
                errors = r.Errors,
                warnings = r.Warnings,
                wolvox = r.Wolvox,
                e_invoice = r.EInvoice,
            }), backend.Record(externalId)?.Status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Panel onayı başarısız: {ExternalId} ({Error})", externalId, ex.GetType().Name);
            // İleti yazma korumasının gerekçesini de taşır (ör. "yazma izni kapalı"); sürücü iletileri bağlantı bilgisi içermez
            return (Error(503, ErrorCodes.WolvoxUnavailable, $"Onay tamamlanamadı: {ex.Message.Split('\n')[0].Trim()} Kaydın durumunu kontrol edin."), null);
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Cari bekleyen kaydın kartının numarası ve paneldeki ad (form ön doldurma). Kayıt cari beklemiyorsa hata.</summary>
    public (UzdResult? Error, string TaxId, string Name) PendingCustomer(string externalId)
    {
        var p = store.UzdGet(externalId);
        if (p is null) return (Error(404, ErrorCodes.NotFound, "Kayıt bulunamadı."), "", "");
        var view = UzdStatus.Derive(p, backend.Record(externalId), Now);
        var (body, _) = UzdContract.Parse(p.BodyJson);
        if (!view.CustomerPending || body is null)
            return (Error(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt cari beklemiyor (durum: {view.State})."), "", "");
        return (null, body.Customer.TaxId.Trim(), body.Customer.Name?.Trim() ?? "");
    }

    /// <summary>
    /// Cari bekleyen kaydı yeniden değerlendirir (kart Mila'da ya da WOLVOX'ta açıldıktan sonra). Kart hâlâ yoksa ya da WOLVOX
    /// sorulamıyorsa kayıt cari bekler durumda kalır. Yalnız depoya yazar.
    /// </summary>
    public async Task<UzdResult> RecheckAsync(string externalId, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var p = store.UzdGet(externalId);
            if (p is null) return Error(404, ErrorCodes.NotFound, "Kayıt bulunamadı.");
            var view = UzdStatus.Derive(p, backend.Record(externalId), Now);
            var (body, _) = UzdContract.Parse(p.BodyJson);
            if (!view.CustomerPending || body is null)
                return Error(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt cari beklemiyor (durum: {view.State}).");
            var (_, failure) = await MatchAsync(body, ct);
            if (failure is { } f)
                return Error(f.Status, f.Code, f.Code == ErrorCodes.CustomerNotFound ? "Bu numarayla aktif cari kartı hâlâ yok." : f.Message);
            var (blocked, releasable) = await CheckPeriodAsync(body, ct);
            if (blocked is not null) return blocked;

            store.UzdBeginIntake(body, p.BodyHash, p.BodyJson, Now);
            var result = await EvaluateAsync(body, releasable, null, ct);
            // Geçici erişim sorunu kaydı serbest bırakmasın: cari bekler durumda kalsın
            if (result.Status == 503) store.UzdFailIntake(externalId, UzdErrors.CustomerPendingMarker, p.IntakeErrors, Now);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError("Panel cari kontrolü başarısız: {ExternalId} ({Error})", externalId, ex.GetType().Name);
            return Error(503, ErrorCodes.WolvoxUnavailable, "WOLVOX ya da işlem kaydı şu an erişilemiyor; biraz sonra yeniden deneyin.");
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<UzdResult> RejectAsync(string externalId, string? reason, string user, CancellationToken ct)
    {
        var text = reason?.Trim() ?? "";
        if (text.Length is < 3 or > 500 || text.Any(c => char.IsControl(c) && c is not ('\n' or '\r')))
            return Error(400, ErrorCodes.ValidationError, "Ret gerekçesi 3-500 karakter olmalı.");
        await _gate.WaitAsync(ct);
        try
        {
            var p = store.UzdGet(externalId);
            if (p is null) return Error(404, ErrorCodes.NotFound, "Kayıt bulunamadı.");
            var s = backend.Record(externalId);
            var view = UzdStatus.Derive(p, s, Now);
            if (!CanReject(p, s, view) || !store.UzdReject(externalId, user, text, Now))
                return Error(409, ErrorCodes.RevisionNotAllowed, $"Bu kayıt reddedilemez (durum: {view.State}).");
            store.Audit(Guid.NewGuid().ToString("N"), externalId, "uzd_reject", "REJECTED");
            return new UzdResult(200, new { ok = true, external_id = externalId, state = UzdStates.Rejected });
        }
        finally
        {
            _gate.Release();
        }
    }
}
