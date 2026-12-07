using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.Collection;

/// <summary>
/// <see cref="Amount"/> = alınan / verilen para: <see cref="InForeign"/> false ise TL, true ise carinin döviz birimi.
/// <see cref="ForeignAccount"/> = carinin hangi hesabına işlenecek (false TL, true döviz); döviz takipli caride seçilmesi zorunlu.
/// Döviz takipli caride kur <see cref="Rate"/> her durumda gerekir (alış = satış = kur).
/// <see cref="Date"/> boşsa bugün; geçmiş gün = o gün + şimdiki saat.
/// </summary>
public sealed record CollectionRequest(
    CollectionKind Kind, long CustomerId, decimal Amount, bool InForeign, decimal? Rate, DateOnly? Date, string? Description, string? Kasa,
    bool? ForeignAccount = null);

public sealed record CollectionPlanResult(
    CollectionRequest Request, CustomerDetails? Customer, string? Kasa, CollectionInput? Input, WritePlan? Plan,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool CanWrite => Errors.Count == 0 && Plan is not null;
    public decimal? AmountTl => Input?.AmountTl;
    public decimal? AmountFx => Input?.AmountFx;
}

public sealed record CollectionWriteOutcome(
    long CustomerMovementId, long CashMovementId, string EvrakNo, int RowsInserted, IReadOnlyList<ColumnResult> Verification, string? VerificationError)
{
    public bool VerifiedClean => VerificationError is null
        && !Verification.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan);
}

/// <summary>
/// Cari tahsilat / tediye (kasa, TL ve döviz) için WOLVOX kaydını hazırlar ve yazar. <see cref="PlanAsync"/> yalnızca OKUR (READ ONLY).
/// <see cref="WriteAsync"/> yazar: çağıran önce <see cref="WriteGuard.Ensure"/> + tahsilat yazma iznini (.env WOLVOX_ALLOW_COLLECTION_WRITE) doğrulamalıdır.
/// Doğrulanmamış durumlar açık hatayla durur: takipsiz cariye döviz hareketi, kasa adı bulunamadı.
/// </summary>
public sealed class CollectionWriteService(WolvoxReadOnlyDb db)
{
    public const int MaxDaysBack = 31;
    public const decimal MaxAmount = 1_000_000_000m;

    /// <summary>CH (cari hareket evrak no) sayacı: FATURAFISSAYAC.SAYACTIPI='CH'; tek olmalı (001: BLKODU 3, 007: 2).</summary>
    public Task<List<long>> ReadCounterIdsAsync(CancellationToken ct = default) =>
        db.QueryAsync("SELECT BLKODU FROM FATURAFISSAYAC WHERE SAYACTIPI = 'CH' ORDER BY BLKODU", null, async r =>
        {
            var list = new List<long>();
            while (await r.ReadAsync(ct)) list.Add(r.GetInt64(0));
            return list;
        }, ct);

    /// <summary>Cari kodundan BLKODU (tam eşleşme); yoksa null.</summary>
    public Task<long?> FindCustomerIdAsync(string code, CancellationToken ct = default) =>
        db.QueryAsync("SELECT FIRST 1 BLKODU FROM CARI WHERE CARIKODU = @c", p => p.Add("@c", code.Trim()),
            async r => await r.ReadAsync(ct) ? r.GetInt64(0) : (long?)null, ct);

    /// <summary>KASA kartındaki ad (büyük/küçük harf duyarsız eşleşir); yoksa null.</summary>
    public async Task<string?> FindKasaAsync(string? name, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(name)) return null;
        var all = await db.QueryAsync("SELECT KASA_ADI FROM KASA", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync(ct)) if (WolvoxReadOnlyDb.GetString(r, 0)?.Trim() is { Length: > 0 } s) list.Add(s);
            return list;
        }, ct);
        return all.FirstOrDefault(k => string.Equals(k, name.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    public async Task<CollectionPlanResult> PlanAsync(CollectionRequest req, string defaultKasa, string user, DateTime now, CancellationToken ct = default)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var reader = new WolvoxWriteContextReader(db);

        if (req.Amount <= 0 || req.Amount > MaxAmount || decimal.Round(req.Amount, 4) != req.Amount)
            errors.Add("Tutar 0'dan büyük, en çok 4 ondalıklı ve en fazla 1.000.000.000 olmalı.");
        var today = DateOnly.FromDateTime(now);
        var date = req.Date ?? today;
        if (date > today) errors.Add("İleri tarihli hareket girilemez.");
        else if (today.DayNumber - date.DayNumber > MaxDaysBack) errors.Add($"En fazla {MaxDaysBack} gün geriye tarihli hareket girilebilir.");
        var description = req.Description?.Trim();
        if (description is { Length: > 100 }) errors.Add("Açıklama en fazla 100 karakter.");   // CARIHR.ACIKLAMA / KASAHR.ACIKLAMA kısa alan: taşmasın

        CustomerDetails? customer = null;
        try { customer = await reader.ReadCustomerAsync(req.CustomerId, ct); }
        catch (InvalidOperationException) { errors.Add($"Cari bulunamadı (BLKODU {req.CustomerId})."); }

        var kasa = await FindKasaAsync(string.IsNullOrWhiteSpace(req.Kasa) ? defaultKasa : req.Kasa, ct);
        if (kasa is null) errors.Add($"Kasa kartı bulunamadı: {(string.IsNullOrWhiteSpace(req.Kasa) ? defaultKasa : req.Kasa)} (şirket kasa adı .env WOLVOX_CASH_NAME).");

        var counterIds = await ReadCounterIdsAsync(ct);
        if (counterIds.Count != 1) errors.Add($"CH evrak sayacı bulunamadı ya da birden fazla ({counterIds.Count}); yazılamaz.");

        decimal? tl = null, fx = null;
        ExchangeRate? rate = null;
        var tracked = false;
        if (customer is not null && errors.Count == 0)
        {
            var settings = await reader.ReadSettingsAsync(ct);
            tracked = customer.CurrencyTracking && !string.IsNullOrWhiteSpace(customer.CurrencySymbol);
            if (!tracked)
            {
                // Döviz takipsiz caride döviz hareketinin WOLVOX'ta referans kaydı yok: yalnız TL
                if (req.InForeign || req.ForeignAccount == true)
                    errors.Add("Bu cari dövizli takipli değil; döviz hareketi girilemez (TL olarak girin).");
                else tl = Math.Round(req.Amount, settings.MoneyPrecision, MidpointRounding.AwayFromZero);
            }
            else
            {
                if (req.ForeignAccount is null)
                    errors.Add($"Hareketin carinin hangi hesabına işleneceğini seçin (TL hesabı ya da {customer.CurrencySymbol!.Trim()} hesabı).");
                if (req.Rate is not { } k || k <= 0 || k > 100000m || decimal.Round(k, 6) != k)
                    errors.Add("Döviz takipli cari için geçerli bir kur gerekli.");
                else
                {
                    if (req.InForeign)
                    {
                        fx = Math.Round(req.Amount, settings.CurrencyPrecision, MidpointRounding.AwayFromZero);
                        tl = Math.Round(fx.Value * k, settings.MoneyPrecision, MidpointRounding.AwayFromZero);
                    }
                    else
                    {
                        tl = Math.Round(req.Amount, settings.MoneyPrecision, MidpointRounding.AwayFromZero);
                        fx = Math.Round(tl.Value / k, settings.CurrencyPrecision, MidpointRounding.AwayFromZero);
                    }
                    rate = new ExchangeRate(customer.CurrencySymbol!.Trim(), k, k, now);
                    if (tl <= 0 || fx <= 0) errors.Add("Tutar çok küçük: karşılığı sıfır.");
                }
            }
        }

        if (errors.Count > 0 || customer is null || kasa is null || tl is null)
            return new CollectionPlanResult(req, customer, kasa, null, null, errors, warnings);

        var at = date == today ? now : date.ToDateTime(TimeOnly.FromDateTime(now));
        var counter = await reader.ReadCounterAsync(counterIds[0], ct);
        var input = new CollectionInput(req.Kind, customer.Id, kasa, at, now, user, description, tl.Value, rate, fx, counter,
            MoneyForeign: tracked && req.InForeign, AccountForeign: tracked && req.ForeignAccount == true);
        var plan = CollectionPlanBuilder.Build(input);
        return new CollectionPlanResult(req, customer, kasa, input, plan, errors, warnings);
    }

    /// <summary>Planı yazar (tek transaction) ve kaydı geri okuyup planla karşılaştırır.</summary>
    public async Task<CollectionWriteOutcome> WriteAsync(CollectionPlanResult built, DefaultValueProfile profile, CancellationToken ct = default)
    {
        if (!built.CanWrite) throw new InvalidOperationException("Plan hatalı; yazılamaz: " + string.Join(" ", built.Errors));
        profile.Apply(built.Plan!);
        var (ids, inserted) = await new WolvoxPlanExecutor(db.Options).ExecuteRowsAsync(built.Plan!, ct);
        var carihr = ids[CollectionPlanBuilder.CustomerAlias];
        var kasaId = ids[CollectionPlanBuilder.CashAlias];
        var counter = built.Input!.Counter;
        var evrak = counter.Format(ids[CollectionPlanBuilder.CounterAlias]);
        try
        {
            var golden = await new CollectionGoldenReader(db).ReadAsync(carihr, CancellationToken.None);
            return new CollectionWriteOutcome(carihr, kasaId, evrak, inserted, CollectionGoldenReader.Compare(built.Plan!, golden, counter), null);
        }
        catch (Exception ex)
        {
            return new CollectionWriteOutcome(carihr, kasaId, evrak, inserted, [], $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }
}
