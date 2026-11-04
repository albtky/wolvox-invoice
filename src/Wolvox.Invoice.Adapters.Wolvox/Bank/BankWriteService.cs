using Wolvox.Invoice.Adapters.Wolvox.Collection;
using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.Bank;

/// <param name="AccountId">BANKA_HESAP.BLKODU (yalnızca Bank).</param>
public sealed record BankRequest(
    BankPostMode Mode, bool Incoming, long CustomerId, decimal Amount, DateOnly Date, string? Description, long? AccountId);

public sealed record BankPlanResult(
    BankRequest Request, CustomerDetails? Customer, string? BankLabel, BankInput? Input, WritePlan? Plan,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings)
{
    public bool CanWrite => Errors.Count == 0 && Plan is not null;
}

public sealed record BankWriteOutcome(
    long CustomerMovementId, long? BankMovementId, string EvrakNo, int RowsInserted, IReadOnlyList<ColumnResult> Verification, string? VerificationError)
{
    public bool VerifiedClean => VerificationError is null
        && !Verification.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan);
}

/// <summary>
/// Banka hareketini (hesap ekstresinden) WOLVOX'a hazırlar/yazar. <see cref="PlanAsync"/> yalnızca OKUR. <see cref="WriteAsync"/> yazar: çağıran önce
/// <c>WriteGuard.Ensure</c> + yazma bayrağını denetlemelidir. Yalnızca TL hesap; dövizli bankada ya da dövizli (USD) hareket istenirse açık hatayla durur.
/// Tarih sınırı yok: ekstre hareketi kendi tarihiyle girilir (en fazla 400 gün geriye, ileri tarih yok).
/// </summary>
public sealed class BankWriteService(WolvoxReadOnlyDb db)
{
    public const int MaxDaysBack = 400;
    public const decimal MaxAmount = 1_000_000_000m;

    /// <summary>Banka hesabı etiketi ve var mı: "BANKA ADI - HESAP TANIMI - TL" (CARIHR.BANKA_ADI; 007 CARIHR 52133 biçimi).</summary>
    public Task<(long Id, string Label, string Currency)?> FindAccountAsync(long accountId, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT H.BLKODU, B.BANKA_ADI, H.TANIMI, H.HESAP_TURU
            FROM BANKA_HESAP H LEFT JOIN BANKA_ADI B ON B.BLKODU = H.BLBNKODU
            WHERE H.BLKODU = @id
            """, p => p.Add("@id", accountId), async r =>
        {
            if (!await r.ReadAsync(ct)) return ((long, string, string)?)null;
            var bank = WolvoxReadOnlyDb.GetString(r, 1)?.Trim();
            var name = WolvoxReadOnlyDb.GetString(r, 2)?.Trim();
            var cur = WolvoxReadOnlyDb.GetString(r, 3)?.Trim() ?? "";
            return (r.GetInt64(0), $"{bank} - {name} - {cur}", cur);   // 007 BANKA_HESAP 4: HESAP_TURU = 'TL' → "… - TL HESABI - TL"
        }, ct);

    /// <summary>WOLVOX banka hesapları (seçim listesi): kod, etiket, IBAN (boş olabilir).</summary>
    public Task<List<(long Id, string Label, string? Iban)>> ListAccountsAsync(CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT H.BLKODU, B.BANKA_ADI, H.TANIMI, H.IBAN_NO, H.HESAP_TURU
            FROM BANKA_HESAP H LEFT JOIN BANKA_ADI B ON B.BLKODU = H.BLBNKODU
            ORDER BY H.BLKODU
            """, null, async r =>
        {
            var list = new List<(long, string, string?)>();
            while (await r.ReadAsync(ct))
                list.Add((r.GetInt64(0), $"{WolvoxReadOnlyDb.GetString(r, 1)?.Trim()} - {WolvoxReadOnlyDb.GetString(r, 2)?.Trim()} - {WolvoxReadOnlyDb.GetString(r, 4)?.Trim()}", WolvoxReadOnlyDb.GetString(r, 3)?.Trim()));
            return list;
        }, ct);

    public async Task<BankPlanResult> PlanAsync(BankRequest req, string user, DateTime now, CancellationToken ct = default)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var reader = new WolvoxWriteContextReader(db);

        if (req.Amount <= 0 || req.Amount > MaxAmount || decimal.Round(req.Amount, 2) != req.Amount)
            errors.Add("Tutar 0'dan büyük, en çok 2 ondalıklı ve en fazla 1.000.000.000 olmalı.");
        var today = DateOnly.FromDateTime(now);
        if (req.Date > today) errors.Add("İleri tarihli hareket girilemez.");
        else if (today.DayNumber - req.Date.DayNumber > MaxDaysBack) errors.Add($"En fazla {MaxDaysBack} gün geriye tarihli hareket girilebilir.");
        var description = req.Description?.Trim();
        if (description is { Length: > 100 }) errors.Add("Açıklama en fazla 100 karakter.");

        CustomerDetails? customer = null;
        try { customer = await reader.ReadCustomerAsync(req.CustomerId, ct); }
        catch (InvalidOperationException) { errors.Add($"Cari bulunamadı (BLKODU {req.CustomerId})."); }

        string? label = null;
        if (req.Mode == BankPostMode.Bank)
        {
            if (req.AccountId is not { } accId) errors.Add("Banka hesabı seçilmedi.");
            else if (await FindAccountAsync(accId, ct) is not { } acc) errors.Add($"Banka hesabı bulunamadı (BANKA_HESAP {accId}).");
            else if (!string.Equals(acc.Currency, "TL", StringComparison.OrdinalIgnoreCase)) errors.Add($"Yalnızca TL banka hesabı desteklenir (hesap türü: {acc.Currency}).");
            else label = acc.Label;
        }

        var counterIds = await new CollectionWriteService(db).ReadCounterIdsAsync(ct);
        if (counterIds.Count != 1) errors.Add($"CH evrak sayacı bulunamadı ya da birden fazla ({counterIds.Count}); yazılamaz.");

        string? tlSymbol = null;
        decimal? tl = null;
        if (customer is not null && errors.Count == 0)
        {
            var settings = await reader.ReadSettingsAsync(ct);
            tl = Math.Round(req.Amount, settings.MoneyPrecision, MidpointRounding.AwayFromZero);
            if (customer.CurrencyTracking && !string.IsNullOrWhiteSpace(customer.CurrencySymbol))
            {
                tlSymbol = customer.CurrencySymbol.Trim();
                warnings.Add($"Cari dövizli takipli ({tlSymbol}): TL hareket yalnızca TL bakiyeyi etkiler, {tlSymbol} bakiyesine yansımaz.");
            }
        }
        if (errors.Count > 0 || customer is null || tl is null)
            return new BankPlanResult(req, customer, label, null, null, errors, warnings);

        var at = req.Date == today ? now : req.Date.ToDateTime(TimeOnly.FromDateTime(now));
        var counter = await reader.ReadCounterAsync(counterIds[0], ct);
        var input = new BankInput(req.Mode, req.Incoming, customer.Id, at, now, user, description, tl.Value, counter, req.AccountId, label, tlSymbol);
        return new BankPlanResult(req, customer, label, input, BankPlanBuilder.Build(input), errors, warnings);
    }

    /// <summary>Planı yazar (tek transaction) ve kaydı geri okuyup planla karşılaştırır.</summary>
    public async Task<BankWriteOutcome> WriteAsync(BankPlanResult built, DefaultValueProfile profile, CancellationToken ct = default)
    {
        if (!built.CanWrite) throw new InvalidOperationException("Plan hatalı; yazılamaz: " + string.Join(" ", built.Errors));
        profile.Apply(built.Plan!);
        var (ids, inserted) = await new WolvoxPlanExecutor(db.Options).ExecuteRowsAsync(built.Plan!, ct);
        var carihr = ids[BankPlanBuilder.CustomerAlias];
        long? bankId = ids.TryGetValue(BankPlanBuilder.BankAlias, out var b) ? b : null;
        var counter = built.Input!.Counter;
        var evrak = counter.Format(ids[BankPlanBuilder.CounterAlias]);
        try
        {
            var golden = await new BankGoldenReader(db).ReadAsync(carihr, CancellationToken.None);
            return new BankWriteOutcome(carihr, bankId, evrak, inserted, BankGoldenReader.Compare(built.Plan!, golden, counter), null);
        }
        catch (Exception ex)
        {
            return new BankWriteOutcome(carihr, bankId, evrak, inserted, [], $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }
}
