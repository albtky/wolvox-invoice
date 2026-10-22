namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>
/// STOKHR satırı (yalnızca stok sayımı için gereken alanlar). <see cref="Type"/> = TUTAR_TURU (1 giriş, 0 çıkış),
/// <see cref="Qty"/> = MIKTARI, <see cref="Amount"/> = KPB_TUTARI (TL), <see cref="In"/>/<see cref="Out"/> = KPB_GMIK/KPB_CMIK,
/// <see cref="FxAmount"/> = DOVIZ_TUTARI, <see cref="CountId"/> = BLSAYIMKODU (sayım fişi).
/// </summary>
public sealed record StockMovement(
    long Id, long StockId, int Type, DateTime Date, string? Depo, decimal Qty, decimal Amount, decimal In, decimal Out,
    decimal? FxAmount, long? CountId, int? AddToCost = null, int? Carryover = null, int? Return = null);

/// <summary>Depo bakiyesi hangi hareketleri sayar? DEPO_ADI'ı boş (NULL) eski hareketler için karar gerekir.</summary>
public sealed class DepoScope
{
    private readonly Func<string?, bool> includes;
    private DepoScope(string label, Func<string?, bool> includes) { Label = label; this.includes = includes; }

    public string Label { get; }
    public bool Includes(string? movementDepo) => includes(Normalize(movementDepo));

    public static string? Normalize(string? depo) => string.IsNullOrWhiteSpace(depo) ? null : depo.Trim();

    /// <summary>Yalnızca bu depoya yazılmış hareketler (DEPO_ADI boş olanlar hiçbir depoya sayılmaz).</summary>
    public static DepoScope Only(string depo) =>
        new($"yalnız {depo}", d => string.Equals(d, Normalize(depo), StringComparison.OrdinalIgnoreCase));

    /// <summary>Bu depo + DEPO_ADI boş olan hareketler (boşlar ana depoya sayılır).</summary>
    public static DepoScope WithNullAs(string depo) =>
        new($"{depo} + boş depo", d => d is null || string.Equals(d, Normalize(depo), StringComparison.OrdinalIgnoreCase));

    /// <summary>Tüm depolar (boş dahil).</summary>
    public static DepoScope All { get; } = new("tüm depolar", _ => true);
}

public sealed record CostResult(decimal? UnitCost, decimal Qty, decimal Amount, int Movements, string? Note);

/// <summary>Saf hesaplar: depo bakiyesi ve WOLVOX "Tip 7" (ağırlıklı ortalama alış) maliyeti. Veritabanına dokunmaz.</summary>
public static class StockCalculator
{
    /// <summary>Bakiye = Σ KPB_GMIK − Σ KPB_CMIK (fiş tarihine kadar; <paramref name="excludeCount"/> fişinin kendi hareketleri hariç).</summary>
    public static decimal Balance(IEnumerable<StockMovement> movements, DateTime asOf, DepoScope scope, long? excludeCount = null) =>
        movements.Where(m => m.Date <= asOf && scope.Includes(m.Depo) && !IsOwn(m, excludeCount)).Sum(m => m.In - m.Out);

    /// <summary>Depo adına göre bakiye (boş depo "" anahtarıyla).</summary>
    public static SortedDictionary<string, decimal> BalancesByDepo(IEnumerable<StockMovement> movements, DateTime asOf)
    {
        var d = new SortedDictionary<string, decimal>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in movements.Where(m => m.Date <= asOf))
        {
            var key = DepoScope.Normalize(m.Depo) ?? "";
            d[key] = d.GetValueOrDefault(key) + m.In - m.Out;
        }
        return d;
    }

    /// <summary>
    /// Tip 7 (001'de doğrulandı, docs/stock-count-module.md §8): Σ KPB_TUTARI / Σ MIKTARI, yalnızca giriş hareketleri
    /// (TUTAR_TURU=1), TARIHI ≤ fiş tarihi, fişin kendi hareketleri hariç; fiyatsız girişler paydaya girer.
    /// </summary>
    public static CostResult WeightedAverage(IEnumerable<StockMovement> movements, DateTime asOf, long? excludeCount = null) =>
        Average(movements, asOf, excludeCount, m => m.Amount);

    /// <summary>Aynı kural, döviz tutarıyla (DOVIZ_TUTARI; HESAP='$' fişlerini sınamak için, kural henüz doğrulanmadı).</summary>
    public static CostResult WeightedAverageFx(IEnumerable<StockMovement> movements, DateTime asOf, long? excludeCount = null) =>
        Average(movements, asOf, excludeCount, m => m.FxAmount ?? 0m);

    /// <summary>Hangi giriş hareketleri ortalamaya girer? Henüz doğrulanmayan adayları denemek için (stock-cost-verify varyant tablosu).</summary>
    public sealed record CostRule(string Label, bool Fx, bool RequireAddToCost, bool SkipDepoCarryover, bool SkipZeroAmount);

    /// <summary>
    /// Şimdiye kadarki en iyi kural (001 fişleri üzerinde ölçüldü, docs/stock-count-module.md §8): yalnız MALIYETE_EKLE=1 girişler;
    /// depo adı dolu DEVIR hareketleri (devir kopyaları) hariç; HESAP='$' fişlerinde döviz tutarı ve tutarı 0 olanlar hariç.
    /// </summary>
    public static CostRule Tip7Rule(bool fx) => new(fx ? "Tip 7 ($)" : "Tip 7 (TL)", fx, true, true, fx);

    public static CostResult WeightedAverage(IEnumerable<StockMovement> movements, DateTime asOf, long? excludeCount, CostRule rule) =>
        Average(movements, asOf, excludeCount, m => rule.Fx ? m.FxAmount ?? 0m : m.Amount,
            m => (!rule.RequireAddToCost || m.AddToCost == 1)
                 && !(rule.SkipDepoCarryover && m.Carryover == 1 && m.Depo is not null)
                 && !(rule.SkipZeroAmount && (rule.Fx ? m.FxAmount ?? 0m : m.Amount) == 0m));

    private static CostResult Average(IEnumerable<StockMovement> movements, DateTime asOf, long? excludeCount, Func<StockMovement, decimal> amount,
        Func<StockMovement, bool>? include = null)
    {
        decimal qty = 0, total = 0;
        var n = 0;
        foreach (var m in movements)
        {
            if (m.Type != 1 || m.Date > asOf || IsOwn(m, excludeCount) || include?.Invoke(m) == false) continue;
            qty += m.Qty; total += amount(m); n++;
        }
        if (n == 0) return new CostResult(null, 0, 0, 0, "Giriş hareketi yok");
        if (qty == 0) return new CostResult(null, qty, total, n, "Giriş miktarı toplamı 0");
        var unit = total / qty;
        // WOLVOX maliyet 0 çıkınca fiyatı boş (NULL) yazar (001: BIRIM_FIYATI boş satırların hepsi Σ tutar = 0)
        if (unit == 0) return new CostResult(null, qty, total, n, "Maliyet 0 (WOLVOX fiyatı boş bırakır)");
        return new CostResult(unit, qty, total, n, unit < 0 ? "Negatif birim maliyet" : null);
    }

    private static bool IsOwn(StockMovement m, long? excludeCount) => excludeCount is { } c && m.CountId == c;
}
