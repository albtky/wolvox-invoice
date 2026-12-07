using System.Globalization;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Collection;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

public sealed class CollectionInputDto
{
    /// <summary>İstemcinin ürettiği tek kullanımlık kimlik: aynı kimlikle ikinci yazım yapılmaz (çift tık / yeniden deneme).</summary>
    public string? ClientId { get; set; }

    /// <summary>"collection" (tahsilat) ya da "payment" (tediye).</summary>
    public string? Kind { get; set; }

    public string? CustomerCode { get; set; }
    public decimal? Amount { get; set; }

    /// <summary>Alınan / verilen para: "TRY" (tutar TL) ya da "FX" (tutar carinin döviz birimi).</summary>
    public string? Currency { get; set; }

    /// <summary>Carinin hangi hesabına işlenecek: "TRY" ya da "FX". Döviz takipli caride zorunlu.</summary>
    public string? Account { get; set; }

    /// <summary>Döviz takipli caride her durumda gerekli.</summary>
    public decimal? Rate { get; set; }
    public string? Date { get; set; }
    public string? Description { get; set; }
}

/// <summary>
/// Cari tahsilat / tediye (kasa; TL ve döviz): önizleme ve "WOLVOX'a işle". Okuma/önizleme WOLVOX'u SALT OKUNUR kullanır.
/// Yazım yalnızca <c>.env WOLVOX_ALLOW_COLLECTION_WRITE=true</c> + <see cref="WriteGuard"/> koşullarıyla (varsayılan KAPALI; DRY_RUN'da yalnızca
/// plan özeti döner) ve istemci kimliği başına bir kez. Kasa şirketin <c>WOLVOX_CASH_NAME</c> ayarından gelir.
/// </summary>
public sealed partial class CollectionService(SubmissionStore store, WolvoxReadOnlyDb db, WebUserStore users, IntegrationOptions options,
    IReadOnlyDictionary<string, string> env, ApiPaths paths, ILogger<CollectionService> log)
{
    public const string WriteFlag = "WOLVOX_ALLOW_COLLECTION_WRITE";
    public const string ProfileFile = "wolvox-collection-zeros.json";

    [GeneratedRegex("^[A-Za-z0-9-]{16,64}$")]
    private static partial Regex ClientIdPattern();

    private readonly CollectionWriteService _writer = new(db);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> WriteLocks = new(StringComparer.OrdinalIgnoreCase);

    public bool WriteFlagOn => bool.TryParse(env.GetValueOrDefault(WriteFlag), out var v) && v;

    /// <summary>WRITE: gerçekten yazılır · DRY_RUN: yalnızca plan · DISABLED: tahsilat yazma izni kapalı.</summary>
    public string WriteMode => options.DryRun || !options.AllowDirectDbWrite ? "DRY_RUN" : WriteFlagOn ? "WRITE" : "DISABLED";

    private string DefaultKasa => env.GetValueOrDefault("WOLVOX_CASH_NAME")?.Trim() ?? "";

    private string? FindProfile()
    {
        var dir = new DirectoryInfo(paths.Root);
        for (var i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "config", ProfileFile);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    /// <summary>Arayüz açılışı: yazma durumu, kasa adı, bugün, son kayıtlar.</summary>
    public object Info() => new
    {
        Mode = WriteMode, WriteEnabled = WriteMode == "WRITE", Kasa = DefaultKasa, Today = DateOnly.FromDateTime(DateTime.Now).ToString("yyyy-MM-dd"),
        MaxDaysBack = CollectionWriteService.MaxDaysBack, Recent = store.ListCollections(30),
    };

    private async Task<(CollectionPlanResult? Plan, InvoiceResponse? Error)> BuildAsync(CollectionInputDto i, string user, CancellationToken ct)
    {
        var kind = i.Kind?.Trim().ToLowerInvariant() switch
        {
            "collection" => (CollectionKind?)CollectionKind.Collection,
            "payment" => CollectionKind.Payment,
            _ => null,
        };
        if (kind is null) return (null, Fail("VALIDATION_ERROR", "Tür 'collection' (tahsilat) ya da 'payment' (tediye) olmalı."));
        if (string.IsNullOrWhiteSpace(i.CustomerCode)) return (null, Fail("VALIDATION_ERROR", "Cari seçilmedi."));
        if (i.Amount is not { } amount) return (null, Fail("VALIDATION_ERROR", "Tutar gerekli."));
        var cur = i.Currency?.Trim().ToUpperInvariant() ?? "TRY";
        if (cur is not ("TRY" or "FX")) return (null, Fail("VALIDATION_ERROR", "Para birimi 'TRY' ya da 'FX' olmalı."));
        var account = string.IsNullOrWhiteSpace(i.Account) ? null : i.Account.Trim().ToUpperInvariant();
        if (account is not (null or "TRY" or "FX")) return (null, Fail("VALIDATION_ERROR", "Hesap 'TRY' ya da 'FX' olmalı."));
        DateOnly? date = null;
        if (!string.IsNullOrWhiteSpace(i.Date))
        {
            if (!DateOnly.TryParseExact(i.Date.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
                return (null, Fail("VALIDATION_ERROR", "Tarih yyyy-MM-dd biçiminde olmalı."));
            date = d;
        }
        var customerId = await _writer.FindCustomerIdAsync(i.CustomerCode, ct);
        if (customerId is null) return (null, Fail("CUSTOMER_NOT_FOUND", $"Cari bulunamadı: {i.CustomerCode.Trim()}"));
        var req = new CollectionRequest(kind.Value, customerId.Value, amount, cur == "FX", i.Rate, date, i.Description, null,
            account is null ? null : account == "FX");
        return (await _writer.PlanAsync(req, DefaultKasa, user, DateTime.Now, ct), null);
    }

    private static object Summary(CollectionPlanResult p) => new
    {
        Kind = p.Request.Kind == CollectionKind.Collection ? "collection" : "payment",
        Customer = p.Customer is null ? null : new { p.Customer.Code, Name = p.Customer.TradeName ?? $"{p.Customer.FirstName} {p.Customer.LastName}".Trim(), Currency = p.Customer.CurrencySymbol, p.Customer.CurrencyTracking },
        p.Kasa, p.AmountTl, p.AmountFx, Rate = p.Input?.Rate?.Sell, Date = p.Input?.At.ToString("yyyy-MM-dd"), p.Input?.Description,
        MoneyForeign = p.Input?.MoneyForeign ?? false, AccountForeign = p.Input?.AccountForeign ?? false,
        EvrakNoPreview = (string?)null,
    };

    /// <summary>Önizleme: cari, kasa, TL/döviz karşılığı, uyarılar (WOLVOX salt okunur; hiçbir şey yazılmaz).</summary>
    public async Task<object> PreviewAsync(CollectionInputDto i, string user, CancellationToken ct)
    {
        var (plan, error) = await BuildAsync(i, user, ct);
        if (error is not null) return error;
        return new { Mode = WriteMode, WriteEnabled = WriteMode == "WRITE", plan!.CanWrite, plan.Errors, plan.Warnings, Summary = Summary(plan) };
    }

    /// <summary>
    /// "WOLVOX'a işle": yeniden planlar, WriteGuard + tahsilat yazma bayrağını denetler, istemci kimliğini atomik ayırır, yazar,
    /// geri okuyup planla karşılaştırır. DRY_RUN'da hiçbir şey yazılmaz (yalnızca plan özeti).
    /// </summary>
    public async Task<object> CommitAsync(CollectionInputDto i, string user, string? ip, CancellationToken ct)
    {
        if (i.ClientId is not { } clientId || !ClientIdPattern().IsMatch(clientId))
            return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter, harf/rakam/tire).");
        if (store.GetCollection(clientId) is { } existing)
            return Fail("ALREADY_POSTED", existing.Status == CollectionStatus.Posted
                ? $"Bu hareket zaten WOLVOX'a işlendi (evrak {existing.EvrakNo})."
                : "Bu hareketin WOLVOX'a yazımı başlamış (ya da yarıda kalmış); WOLVOX'ta cari hareketi kontrol edin, yeniden yazılmaz.");

        var (plan, error) = await BuildAsync(i, user, ct);
        if (error is not null) return error;
        if (!plan!.CanWrite) return Fail("PLAN_ERROR", plan.Errors.ToArray());

        if (WriteMode == "DRY_RUN")
        {
            users.Audit(user, "collection_commit", "DRY_RUN", clientId, ip);
            return new { DryRun = true, Written = false, Summary = Summary(plan), Warnings = plan.Warnings.Append("Prova: DRY_RUN açık ya da yazma izni kapalı; WOLVOX'a hiçbir şey yazılmadı.") };
        }
        if (WriteMode == "DISABLED")
        {
            users.Audit(user, "collection_commit", "WRITE_DISABLED", clientId, ip);
            return Fail("COLLECTION_WRITE_DISABLED", $"WOLVOX'a tahsilat/tediye yazımı kapalı ({WriteFlag}=true değil). Sunucu yöneticisi açabilir.");
        }
        try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
        catch (InvalidOperationException ex)
        {
            users.Audit(user, "collection_commit", "WRITE_DENIED", clientId, ip, ex.Message);
            return Fail("WRITE_DENIED", ex.Message);
        }
        var profilePath = FindProfile();
        if (profilePath is null)
            return Fail("PROFILE_MISSING", $"config\\{ProfileFile} bulunamadı; tahsilat yazımı için gerekli.");

        var gate = WriteLocks.GetOrAdd(db.Options.Database, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            var input = plan.Input!;
            var entry = new CollectionEntry(clientId, i.Kind!.Trim().ToLowerInvariant(), input.CustomerId, plan.Customer!.Code,
                plan.Customer.TradeName ?? $"{plan.Customer.FirstName} {plan.Customer.LastName}".Trim(), input.AmountTl, input.AmountFx,
                input.Rate?.Symbol, input.Rate?.Sell, input.Kasa, input.Description, new DateTimeOffset(input.At), CollectionStatus.Posting, null, null,
                user, DateTimeOffset.Now, null, MoneyForeign: input.MoneyForeign, AccountForeign: input.AccountForeign);
            if (!store.TryBeginCollection(entry)) return Fail("ALREADY_POSTED", "Bu hareket zaten işleniyor ya da işlendi.");
            CollectionWriteOutcome outcome;
            try
            {
                // Yazımdan hemen önce yeniden planla (kasa/sayaç/cari anlık doğrulansın); sayaç değeri yazım anında generator'dan alınır
                var fresh = await _writer.PlanAsync(new CollectionRequest(plan.Request.Kind, plan.Request.CustomerId, plan.Request.Amount, plan.Request.InForeign,
                    plan.Request.Rate, plan.Request.Date, plan.Request.Description, null, plan.Request.ForeignAccount), DefaultKasa, user, DateTime.Now, ct);
                outcome = await _writer.WriteAsync(fresh, DefaultValueProfile.Load(profilePath), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Kayıt transaction'ı geri alındı (WOLVOX'ta hareket yok): aynı kimlik yeniden denenebilir
                store.AbortCollection(clientId);
                log.LogError(ex, "Tahsilat/tediye WOLVOX'a yazılamadı {Id}", clientId);
                users.Audit(user, "collection_commit", "WOLVOX_ERROR", clientId, ip, ex.GetType().Name);
                return Fail("WOLVOX_ERROR", "WOLVOX'a yazılamadı (işlem geri alındı): " + ex.Message.Split('\n')[0]);
            }

            var issues = outcome.Verification
                .Where(v => v.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan)
                .Select(v => $"{v.Table}.{v.Column}: plan {v.Plan ?? "∅"}, WOLVOX {v.Golden ?? "∅"}").ToList();
            var detail = $"{outcome.RowsInserted} satır, CARIHR {outcome.CustomerMovementId}";
            store.FinishCollection(clientId, outcome.CustomerMovementId, outcome.EvrakNo, detail);
            users.Audit(user, "collection_commit", "POSTED", clientId, ip, $"{entry.Kind} {outcome.EvrakNo}; {detail}");
            log.LogInformation("Tahsilat/tediye WOLVOX'a işlendi: {User} {Id} {Kind} {Evrak} CARIHR {CarihrId}", user, clientId, entry.Kind, outcome.EvrakNo, outcome.CustomerMovementId);
            var warnings = plan.Warnings.ToList();
            if (outcome.VerificationError is not null || issues.Count > 0)
                warnings.Add("Hareket yazıldı; geri okuma kontrolünde fark var, WOLVOX'ta cari hareketi kontrol edin.");
            return new
            {
                Written = true, DryRun = false, outcome.EvrakNo, outcome.CustomerMovementId, outcome.CashMovementId, Summary = Summary(plan), Warnings = warnings,
                Verification = new { Clean = outcome.VerifiedClean, Issues = issues, outcome.VerificationError },
            };
        }
        finally { gate.Release(); }
    }

    /// <summary>
    /// Kolay Fatura'dan işlenmiş hareketi WOLVOX'un kendi silme biçimiyle siler (CARIHR + KASAHR SILINDI=1; fiziksel silme yok).
    /// Yalnızca bu ekrandan işlenmiş (POSTED) ve silinmemiş kayıt; aynı yazma bayrağı + WriteGuard koşulları; WOLVOX'ta kayıt değişmişse dokunulmaz.
    /// </summary>
    public async Task<object> DeleteAsync(string clientId, string user, string? ip, CancellationToken ct)
    {
        if (!ClientIdPattern().IsMatch(clientId ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz kayıt kimliği.");
        var e = store.GetCollection(clientId!);
        if (e is null) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        if (e.DeletedAt is not null) return Fail("ALREADY_DELETED", "Bu hareket zaten silinmiş.");
        if (e.Status != CollectionStatus.Posted || e.CariHrId is not { } carihrId || e.EvrakNo is null)
            return Fail("NOT_POSTED", "Yalnızca WOLVOX'a işlenmiş hareket silinebilir.");
        if (WriteMode == "DRY_RUN") return Fail("DRY_RUN", "Prova modu açık (DRY_RUN): silme yapılmaz.");
        if (WriteMode == "DISABLED") return Fail("COLLECTION_WRITE_DISABLED", $"WOLVOX'a tahsilat/tediye yazımı kapalı ({WriteFlag}=true değil).");
        try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
        catch (InvalidOperationException ex)
        {
            users.Audit(user, "collection_delete", "WRITE_DENIED", clientId, ip, ex.Message);
            return Fail("WRITE_DENIED", ex.Message);
        }
        var gate = WriteLocks.GetOrAdd(db.Options.Database, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            CollectionDeleter.Outcome outcome;
            try
            {
                var kind = e.Kind == "payment" ? CollectionKind.Payment : CollectionKind.Collection;
                outcome = await new CollectionDeleter(db.Options).DeleteAsync(carihrId, e.EvrakNo, e.CustomerId, kind, e.AmountTl, user, DateTime.Now, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Tahsilat/tediye WOLVOX'tan silinemedi {Id}", clientId);
                users.Audit(user, "collection_delete", "WOLVOX_ERROR", clientId, ip, ex.GetType().Name);
                return Fail("WOLVOX_ERROR", "WOLVOX'ta silinemedi (işlem geri alındı): " + ex.Message.Split('\n')[0]);
            }
            store.MarkCollectionDeleted(clientId!, user);
            users.Audit(user, "collection_delete", outcome == CollectionDeleter.Outcome.Deleted ? "DELETED" : "ALREADY_DELETED_IN_WOLVOX", clientId, ip, $"{e.EvrakNo} CARIHR {carihrId}");
            log.LogInformation("Tahsilat/tediye silindi: {User} {Id} {Evrak} CARIHR {CarihrId} ({Outcome})", user, clientId, e.EvrakNo, carihrId, outcome);
            return new { Deleted = true, e.EvrakNo, AlreadyDeletedInWolvox = outcome == CollectionDeleter.Outcome.AlreadyDeletedInWolvox };
        }
        finally { gate.Release(); }
    }}
