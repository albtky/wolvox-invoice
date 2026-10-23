using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

public sealed record StockCountItemInput(long StockId, string Code, decimal Counted);

public sealed record StockCountWritePlanResult(
    string Depo, DateTime At, StockCountWriteInput? Input, WritePlan? Plan, IReadOnlyList<StockCountWriteLine> Lines,
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings, decimal? Total, string Hash)
{
    public bool CanWrite => Errors.Count == 0 && Plan is not null;
}

public sealed record StockCountWriteOutcome(
    long CountId, int RowsInserted, string? FirstEvrak, string? LastEvrak, IReadOnlyList<ColumnResult> Verification, string? VerificationError)
{
    public bool VerifiedClean => VerificationError is null
        && !Verification.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan);
}

/// <summary>
/// Sayımı WOLVOX'un kendi kayıt biçimiyle (fiş + satır + stok hareketi) hazırlar ve yazar.
/// <see cref="PlanAsync"/> yalnızca OKUR (READ ONLY): sistem bakiyesi, Tip 7 TL maliyeti, sayaç, plan. <see cref="WriteAsync"/> yazar:
/// çağıran önce <see cref="WriteGuard.Ensure"/> + sayım yazma iznini (.env WOLVOX_ALLOW_STOCKCOUNT_WRITE) doğrulamalıdır.
/// Bakiye değişmişse (önizlemeden sonra hareket geldiyse) hash uyuşmaz ve yazılmaz.
/// </summary>
public sealed class StockCountWriteService(WolvoxReadOnlyDb db)
{
    private readonly StockCountReader _reader = new(db);

    /// <summary>Önizleme ile yazım arasında sayım girdisi/bakiye değişmediğini kanıtlayan özet.</summary>
    public static string HashOf(string depo, IEnumerable<StockCountWriteLine> lines)
    {
        var sb = new StringBuilder(depo.Trim().ToUpperInvariant());
        foreach (var l in lines.OrderBy(l => l.StockId))
            sb.Append('|').Append(l.StockId).Append(':').Append(l.System.ToString(CultureInfo.InvariantCulture)).Append(':').Append(l.Counted.ToString(CultureInfo.InvariantCulture));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()))).ToLowerInvariant()[..16];
    }

    public async Task<StockCountWritePlanResult> PlanAsync(string depo, IReadOnlyList<StockCountItemInput> items, string user, DateTime now, CancellationToken ct = default, string? headerNote = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var depots = await _reader.ReadDepotsAsync(ct);
        var canonical = depots.Names.FirstOrDefault(n => string.Equals(n, depo?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (canonical is null) errors.Add($"Depo bulunamadı: {depo}");
        if (items.Count == 0) errors.Add("Sayımda ürün yok.");
        foreach (var d in items.GroupBy(i => i.StockId).Where(g => g.Count() > 1)) errors.Add($"Aynı stok birden fazla satırda: {d.First().Code}");
        foreach (var i in items.Where(i => i.Counted < 0)) errors.Add($"Sayılan adet eksi olamaz: {i.Code}");

        var at = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);   // WOLVOX fiş/hareket tarihini dakika hassasiyetinde yazar
        if (errors.Count > 0 || canonical is null) return new StockCountWritePlanResult(canonical ?? depo ?? "", at, null, null, [], errors, warnings, null, "");

        var movements = await _reader.ReadMovementsAsync(items.Select(i => i.StockId), ct);
        var infos = await _reader.ReadStockInfoAsync(items.Select(i => i.StockId), ct);
        var lines = new List<StockCountWriteLine>();
        var scope = DepoScope.Only(canonical);
        foreach (var i in items)
        {
            if (!infos.TryGetValue(i.StockId, out var info)) { errors.Add($"Stok kartı bulunamadı: {i.Code}"); continue; }
            var ms = movements.Where(m => m.StockId == i.StockId).ToList();
            var system = StockCalculator.Balance(ms, now, scope);   // bakiye ve maliyet "şimdi"ye göre (fiş tarihi dakikaya yuvarlanır, hareketler kaçmasın)
            var cost = StockCalculator.WeightedAverage(ms, now, null, StockCalculator.Tip7Rule(false));
            // Karar 2: fişe fiyat yalnız kuralın doğruladığı (uyarısız) satırlarda yazılır; belirsiz/yok → boş
            var price = cost.UnitCost is not null && cost.Note is null ? cost.UnitCost : null;
            if (cost.UnitCost is not null && cost.Note is not null) warnings.Add($"{i.Code}: maliyet uyarılı ({cost.Note}); fişe fiyat yazılmaz.");
            lines.Add(new StockCountWriteLine(i.StockId, i.Code, info.Unit, i.Counted, system, price, info.MainStockCode));
        }
        var shIds = await _reader.ReadShCounterIdsAsync(ct);
        if (shIds.Count != 1) errors.Add($"SH evrak sayacı bulunamadı ya da birden fazla ({shIds.Count}); yazılamaz.");
        if (!lines.Any(l => l.Diff != 0)) errors.Add("Hiçbir üründe fark yok; yazılacak bir şey yok.");
        var hash = HashOf(canonical, lines);
        if (errors.Count > 0) return new StockCountWritePlanResult(canonical, at, null, null, lines, errors, warnings, null, hash);

        var counter = await new WolvoxWriteContextReader(db).ReadCounterAsync(shIds[0], ct);
        var input = new StockCountWriteInput(canonical, at, now, user, counter, lines, HeaderNote: headerNote);
        var plan = StockCountPlanBuilder.Build(input);
        var total = lines.Where(l => l.Diff != 0).Select(StockCountPlanBuilder.LineTotal).Where(t => t is not null).Sum(t => t);
        var withoutCost = lines.Count(l => l.Diff != 0 && l.UnitCost is null);
        if (withoutCost > 0) warnings.Add($"{withoutCost} satırda birim maliyet yok: fişte fiyat/tutar boş yazılır (WOLVOX da bu satırlarda çoğunlukla boş bırakır).");
        return new StockCountWritePlanResult(canonical, at, input, plan, lines, errors, warnings, total, hash);
    }

    /// <summary>
    /// Planı yazar (tek transaction) ve fişi geri okuyup planla karşılaştırır. <paramref name="expectedHash"/> önizlemedeki özettir:
    /// yeniden planlanan bakiye/adetler farklıysa hiçbir şey yazılmaz (<see cref="InvalidOperationException"/>).
    /// </summary>
    public async Task<StockCountWriteOutcome> WriteAsync(StockCountWritePlanResult built, string expectedHash, DefaultValueProfile profile, CancellationToken ct = default)
    {
        if (!built.CanWrite) throw new InvalidOperationException("Plan hatalı; yazılamaz: " + string.Join(" ", built.Errors));
        if (!string.Equals(built.Hash, expectedHash, StringComparison.Ordinal))
            throw new InvalidOperationException("Sistem bakiyesi ya da sayılan adet önizlemeden sonra değişti; önizlemeyi yenileyin.");
        profile.Apply(built.Plan!);
        var (ids, inserted) = await new WolvoxPlanExecutor(db.Options).ExecuteRowsAsync(built.Plan!, ct);
        var countId = ids[StockCountPlanBuilder.HeaderAlias];
        var counter = built.Input!.ShCounter;
        var n = built.Plan!.RowsOf("STOKHR").Count();
        string? first = null, last = null;
        if (n > 0)
        {
            first = counter.Format(ids[StockCountPlanBuilder.CounterAlias(1)]);
            last = counter.Format(ids[StockCountPlanBuilder.CounterAlias(n)]);
        }
        try
        {
            var golden = await new StockCountGoldenReader(db).ReadAsync(countId, CancellationToken.None);
            return new StockCountWriteOutcome(countId, inserted, first, last, CompareToGolden(built.Plan!, golden, counter), null);
        }
        catch (Exception ex)
        {
            return new StockCountWriteOutcome(countId, inserted, first, last, [], $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }

    /// <summary>Plan ↔ fiş karşılaştırması (referans fişle ya da yazılan fişle). STOKHR.KAYIT_TARIHI satır başına değişir: karşılaştırılmaz.</summary>
    public static IReadOnlyList<ColumnResult> CompareToGolden(WritePlan plan, GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter) =>
        PlanComparer.Compare(plan, golden, counter, CounterAliases(golden, counter))
            .Where(r => !(r.Table == "STOKHR" && r.Column == "KAYIT_TARIHI"))
            .ToList();

    /// <summary>SAYAC#k → k. hareketin EVRAK_NO sayısı (ön/son ek atılarak).</summary>
    public static Dictionary<string, long> CounterAliases(GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        if (!golden.Tables.TryGetValue("STOKHR", out var rows)) return map;
        for (var i = 0; i < rows.Count; i++)
        {
            var no = (rows[i].GetValueOrDefault("EVRAK_NO") as string)?.Trim();
            if (no is null) continue;
            var core = no;
            if (counter.Prefix is { } p && core.StartsWith(p, StringComparison.Ordinal)) core = core[p.Length..];
            if (counter.Suffix is { } s && core.EndsWith(s, StringComparison.Ordinal)) core = core[..^s.Length];
            if (long.TryParse(core, out var v)) map[StockCountPlanBuilder.CounterAlias(i + 1)] = v;
        }
        return map;
    }
}
