using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Core.Stock;

/// <summary>WOLVOX STOK kaydı (salt okunur görünüm).</summary>
public sealed record StockRecord(
    long Id,          // STOK.BLKODU
    string Code,      // STOK.STOKKODU (UNIQUE)
    string Name,      // STOK.STOK_ADI
    string? Unit,     // STOK.BIRIMI
    decimal? VatRate, // STOK.KDV_ORANI
    bool Active);     // STOK.AKTIF (STOK tablosunda SILINDI kolonu yok)

public interface IStockLookup
{
    /// <summary>Verilen kodlara ait kayıtları döner (pasifler dahil); bulunmayan kodlar sonuçta yer almaz.</summary>
    Task<IReadOnlyDictionary<string, StockRecord>> FindByCodesAsync(IReadOnlyCollection<string> codes, CancellationToken ct = default);
}

public sealed record StockMatchResult(
    IReadOnlyDictionary<string, StockRecord> Stocks,
    IReadOnlyList<string> MissingCodes,
    IReadOnlyList<string> InactiveCodes,
    IReadOnlyList<string> Warnings)
{
    public bool Success => MissingCodes.Count == 0 && InactiveCodes.Count == 0;
}

/// <summary>Stok eşleştirme yalnızca stock_code ile yapılır.</summary>
public sealed class StockMatcher(IStockLookup lookup)
{
    public async Task<StockMatchResult> MatchAsync(IReadOnlyList<InvoiceItem> items, CancellationToken ct = default)
    {
        var codes = items.Select(i => i.StockCode.Trim()).Distinct(StringComparer.Ordinal).ToList();
        var found = await lookup.FindByCodesAsync(codes, ct);

        var missing = codes.Where(c => !found.ContainsKey(c)).ToList();
        var inactive = codes.Where(c => found.TryGetValue(c, out var s) && !s.Active).ToList();

        var warnings = new List<string>();
        for (var i = 0; i < items.Count; i++)
        {
            if (!found.TryGetValue(items[i].StockCode.Trim(), out var s)) continue;
            // WOLVOX satırda farklı KDV'ye izin veriyor (senaryo 5); engellemiyoruz, işaretliyoruz.
            if (s.VatRate is { } rate && rate != items[i].VatRate)
                warnings.Add($"items[{i}]: KDV %{items[i].VatRate}, stok kartında %{rate}");
            if (!string.IsNullOrEmpty(s.Unit) && !string.Equals(s.Unit, items[i].Unit, StringComparison.OrdinalIgnoreCase))
                warnings.Add($"items[{i}]: birim '{items[i].Unit}', stok kartında '{s.Unit}'");
        }

        return new StockMatchResult(found, missing, inactive, warnings);
    }
}
