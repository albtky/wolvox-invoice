namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>Sayılan bir stok (oturumdan).</summary>
public sealed record CountedStock(long StockId, string Code, string? Name, string? Barcode, decimal Counted);

/// <summary>
/// Maliyet durumu: <see cref="Rule"/> = Tip 7 kuralıyla hesaplandı (001'de ~%99,5 doğrulandı, "tahmini"), <see cref="Uncertain"/> = hesaplandı
/// ama uyarı var (ör. negatif maliyet), <see cref="None"/> = hesaplanamadı (WOLVOX da çoğunlukla fiyatı boş bırakır).
/// </summary>
public static class CostState
{
    public const string Rule = "RULE";
    public const string Uncertain = "UNCERTAIN";
    public const string None = "NONE";
}

public sealed record PreviewLine(
    long StockId, string Code, string? Name, string? Barcode,
    decimal Counted, decimal System, decimal Diff,
    decimal? UnitCost, decimal? DiffValue, string CostState, string? CostNote,
    decimal OtherDepos, decimal BlankDepo, decimal TotalBefore, decimal TotalAfter,
    IReadOnlyList<string> Warnings);

public sealed record PreviewTotals(
    int Lines, int LinesWithDiff, int Increases, int Decreases, decimal IncreaseValue, decimal DecreaseValue, decimal NetValue,
    int DiffLinesWithoutCost, decimal TotalStockEffect, int DoubleCountRisks);

public sealed record StockCountPreview(string Depo, DateTime AsOf, IReadOnlyList<PreviewLine> Lines, PreviewTotals Totals, IReadOnlyList<string> Warnings);

/// <summary>
/// Sayım önizlemesi (saf hesap, WOLVOX'a dokunmaz): sistem bakiyesi (yalnız sayımın deposu, DEPO_ADI boş hareketler sayılmaz),
/// fark = sayılan − sistem, Tip 7 TL maliyeti ve farkın TL karşılığı; tüm depolar toplamına etkisi ve çift sayım riski.
/// </summary>
public static class StockCountPreviewBuilder
{
    public static StockCountPreview Build(string depo, IEnumerable<CountedStock> counted, IReadOnlyCollection<StockMovement> movements, DateTime asOf)
    {
        var byStock = movements.GroupBy(m => m.StockId).ToDictionary(g => g.Key, g => g.ToList());
        var scope = DepoScope.Only(depo);
        var depoKey = DepoScope.Normalize(depo) ?? "";
        var lines = new List<PreviewLine>();
        foreach (var c in counted.OrderBy(c => c.Code, StringComparer.OrdinalIgnoreCase))
        {
            var ms = (IReadOnlyList<StockMovement>)(byStock.GetValueOrDefault(c.StockId) ?? []);
            var system = StockCalculator.Balance(ms, asOf, scope);
            var diff = c.Counted - system;
            var cost = StockCalculator.WeightedAverage(ms, asOf, null, StockCalculator.Tip7Rule(false));
            var state = cost.UnitCost is null ? CostState.None : cost.Note is null ? CostState.Rule : CostState.Uncertain;
            decimal? value = cost.UnitCost is { } u ? Math.Round(diff * u, 2, MidpointRounding.AwayFromZero) : null;

            var perDepo = StockCalculator.BalancesByDepo(ms, asOf);
            var blank = perDepo.GetValueOrDefault("");
            var others = perDepo.Where(kv => kv.Key.Length > 0 && !string.Equals(kv.Key, depoKey, StringComparison.OrdinalIgnoreCase)).Sum(kv => kv.Value);
            var totalBefore = perDepo.Values.Sum();

            var warnings = new List<string>();
            if (diff > 0 && others + blank > 0)
                warnings.Add($"ÇİFT SAYIM RİSKİ: başka depolarda/depo adı boş hareketlerde {Fmt(others + blank)} adet görünüyor; sayım yalnız {depo} deposunu düzeltir, tüm depolar toplamı {Fmt(diff)} artar.");
            if (system < 0) warnings.Add($"Sistem bakiyesi negatif ({Fmt(system)}).");
            if (cost.Note is { } note && cost.UnitCost is not null) warnings.Add(note);
            if (diff != 0 && cost.UnitCost is null) warnings.Add("Maliyet doğrulanamadı: farkın TL karşılığı hesaplanamadı.");

            lines.Add(new PreviewLine(c.StockId, c.Code, c.Name, c.Barcode, c.Counted, system, diff, cost.UnitCost, value, state,
                cost.Note, others, blank, totalBefore, totalBefore + diff, warnings));
        }

        var withDiff = lines.Where(l => l.Diff != 0).ToList();
        var inc = withDiff.Where(l => l.Diff > 0).ToList();
        var dec = withDiff.Where(l => l.Diff < 0).ToList();
        var totals = new PreviewTotals(
            lines.Count, withDiff.Count, inc.Count, dec.Count,
            inc.Sum(l => l.DiffValue ?? 0m), dec.Sum(l => l.DiffValue ?? 0m), withDiff.Sum(l => l.DiffValue ?? 0m),
            withDiff.Count(l => l.DiffValue is null), withDiff.Sum(l => l.Diff),
            lines.Count(l => l.Warnings.Any(w => w.StartsWith("ÇİFT SAYIM", StringComparison.Ordinal))));

        var general = new List<string> { "ÖNİZLEME: WOLVOX'a hiçbir şey yazılmadı. Maliyet WOLVOX'un Tip 7 (ağırlıklı ortalama, TL) mantığıyla hesaplanır ve tahminidir." };
        if (totals.DiffLinesWithoutCost > 0)
            general.Add($"{totals.DiffLinesWithoutCost} satırın maliyeti doğrulanamadı; TL toplamına girmedi.");
        if (totals.DoubleCountRisks > 0)
            general.Add($"{totals.DoubleCountRisks} satırda çift sayım riski var (ürün başka depoda da görünüyor). Çarşıyapı/Belsa ilk sayımında ana depodan transfer yapılmadıysa tüm depolar toplamı artar.");
        return new StockCountPreview(depo, asOf, lines, totals, general);
    }

    private static string Fmt(decimal v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
