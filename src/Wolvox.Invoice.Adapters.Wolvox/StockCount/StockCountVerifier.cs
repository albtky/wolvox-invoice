namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>
/// WOLVOX'un yazdığı sayım fişini kendi hesabımızla karşılaştırır (compare-golden mantığı, yalnızca okuma):
/// birim fiyat (Tip 7), toplam tutar, sistem bakiyesi (MIKTARI_ENV) ve fark tutarlılığı.
/// </summary>
public static class StockCountVerifier
{
    public const decimal PriceTolerance = 0.0005m;
    /// <summary>Büyük fiyatlarda WOLVOX tutarları 4 haneye yuvarlandığı için göreli pay (milyonda 10).</summary>
    public const decimal PriceRelativeTolerance = 0.00001m;

    public static bool SamePrice(decimal wolvox, decimal ours) =>
        Math.Abs(wolvox - ours) <= Math.Max(PriceTolerance, Math.Abs(wolvox) * PriceRelativeTolerance);
    public const decimal TotalTolerance = 0.01m;
    public const decimal QtyTolerance = 0.0001m;

    public enum PriceVerdict
    {
        /// <summary>WOLVOX fiyatı = hesabımız.</summary>
        Match,
        /// <summary>İkisi de fiyat yazmıyor/üretmiyor.</summary>
        BothEmpty,
        /// <summary>Hesabımız fiyat üretti, WOLVOX boş bırakmış.</summary>
        WolvoxEmpty,
        /// <summary>WOLVOX fiyat yazmış, biz üretemedik.</summary>
        OursEmpty,
        Mismatch,
        /// <summary>Maliyet tipi 7 değil, denetlenmedi.</summary>
        NotChecked,
    }

    public sealed record LineResult(
        StockCountReader.CountLine Line, PriceVerdict Price, CostResult Cost, CostResult CostFx, bool FxMatches,
        bool TotalOk, bool DiffOk, IReadOnlyDictionary<string, bool> BalanceMatches, decimal? BalanceStrict);

    /// <summary>Denenen maliyet kuralı adayları (fişin HESAP'ına göre TL/döviz tutarı seçilir).</summary>
    public static IReadOnlyList<StockCalculator.CostRule> Variants(bool fx) =>
    [
        new("A hepsi", fx, false, false, false),
        new("B ME=1", fx, true, false, false),
        new("C ME=1, depolu devir yok", fx, true, true, false),
        new("D ME=1, tutarı 0 olan yok", fx, true, false, true),
        new("E ME=1, devir+0 yok", fx, true, true, true),
        new("F depolu devir yok", fx, false, true, false),
    ];

    /// <summary>Varyant başına: WOLVOX fiyatı dolu satırlarda eşleşen / farklı sayısı ve WOLVOX boş satırda bizim de boş çıkan sayısı.</summary>
    public sealed record VariantScore(string Label, int Match, int Mismatch, int EmptyOk, int EmptyWrong);

    public static IReadOnlyList<VariantScore> ScoreVariants(
        StockCountReader.CountHeader header, IEnumerable<StockCountReader.CountLine> lines, IReadOnlyCollection<StockMovement> movements)
    {
        var byStock = movements.GroupBy(m => m.StockId).ToDictionary(g => g.Key, g => g.ToList());
        var scores = new List<VariantScore>();
        foreach (var rule in Variants(header.Account == "$"))
        {
            int match = 0, mismatch = 0, emptyOk = 0, emptyWrong = 0;
            foreach (var line in lines)
            {
                var ms = byStock.GetValueOrDefault(line.StockId) ?? [];
                var c = StockCalculator.WeightedAverage(ms, header.Date, header.Id, rule).UnitCost;
                if (line.UnitPrice is null) { if (c is null) emptyOk++; else emptyWrong++; }
                else if (c is { } u && SamePrice(line.UnitPrice.Value, u)) match++;
                else mismatch++;
            }
            scores.Add(new VariantScore(rule.Label, match, mismatch, emptyOk, emptyWrong));
        }
        return scores;
    }

    public sealed record CountResult(StockCountReader.CountHeader Header, IReadOnlyList<LineResult> Lines)
    {
        public int Count(PriceVerdict v) => Lines.Count(l => l.Price == v);
        public int BalanceOk(string scope) => Lines.Count(l => l.BalanceMatches.GetValueOrDefault(scope));
    }

    /// <summary>Denenen depo kuralları (anahtar = DepoScope.Label); fişin deposuna göre kurulur.</summary>
    public static IReadOnlyList<DepoScope> Scopes(string? countDepo, string? mainDepo)
    {
        var list = new List<DepoScope>();
        if (countDepo is not null)
        {
            list.Add(DepoScope.Only(countDepo));
            list.Add(DepoScope.WithNullAs(countDepo));
        }
        else if (mainDepo is not null)
        {
            list.Add(DepoScope.WithNullAs(mainDepo));   // fişin deposu boş: boş depo hareketleri ana depo gibi
        }
        list.Add(DepoScope.All);
        return list;
    }

    public static CountResult Verify(
        StockCountReader.CountHeader header, IEnumerable<StockCountReader.CountLine> lines, IReadOnlyCollection<StockMovement> movements,
        string? mainDepo)
    {
        var byStock = movements.GroupBy(m => m.StockId).ToDictionary(g => g.Key, g => g.ToList());
        var scopes = Scopes(header.Depo, mainDepo);
        var results = new List<LineResult>();
        foreach (var line in lines)
        {
            var ms = (IReadOnlyList<StockMovement>)(byStock.GetValueOrDefault(line.StockId) ?? []);
            var cost = StockCalculator.WeightedAverage(ms, header.Date, header.Id, StockCalculator.Tip7Rule(header.Account == "$"));
            var costFx = StockCalculator.WeightedAverage(ms, header.Date, header.Id, StockCalculator.Tip7Rule(header.Account != "$"));   // öbür para birimi (bilgi)

            PriceVerdict verdict;
            if (header.CostType != 7) verdict = PriceVerdict.NotChecked;
            else if (line.UnitPrice is null) verdict = cost.UnitCost is null ? PriceVerdict.BothEmpty : PriceVerdict.WolvoxEmpty;
            else if (cost.UnitCost is null) verdict = PriceVerdict.OursEmpty;
            else verdict = SamePrice(line.UnitPrice.Value, cost.UnitCost.Value) ? PriceVerdict.Match : PriceVerdict.Mismatch;

            var fxMatches = line.UnitPrice is { } up && costFx.UnitCost is { } fc && SamePrice(up, fc);
            var totalOk = line.UnitPrice is null || line.Diff is null || line.Total is null
                          || Math.Abs(line.Diff.Value * line.UnitPrice.Value - line.Total.Value) <= TotalTolerance;
            var diffOk = line.Diff is null || Math.Abs((line.Counted ?? 0m) - (line.Env ?? 0m) - line.Diff.Value) <= QtyTolerance;

            var env = line.Env ?? 0m;
            var balances = scopes.ToDictionary(s => s.Label,
                s => Math.Abs(StockCalculator.Balance(ms, header.Date, s, header.Id) - env) <= QtyTolerance);
            results.Add(new LineResult(line, verdict, cost, costFx, fxMatches, totalOk, diffOk, balances,
                scopes.Count > 0 ? StockCalculator.Balance(ms, header.Date, scopes[0], header.Id) : null));
        }
        return new CountResult(header, results);
    }
}
