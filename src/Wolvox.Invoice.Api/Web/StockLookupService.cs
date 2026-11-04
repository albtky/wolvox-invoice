using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Sayım sayfasındaki "Stok ara": barkod (ana/ek), stok kodu ya da ürün adıyla stok bulur; seçilen stokun depo bazında güncel adedini (kutucuklar)
/// ve hangi sayım oturumlarında sayıldığını döner. WOLVOX SALT OKUNUR (STOKHR bakiyesi: Σ giriş − Σ çıkış, depo adına göre; DEPO_ADI boş hareketler
/// ayrı "Depo belirtilmemiş" kutusunda gösterilir). Hiçbir şey yazılmaz.
/// </summary>
public sealed class StockLookupService(SubmissionStore store, WolvoxReadOnlyDb db, WolvoxDirectory directory)
{
    private readonly StockCountReader _reader = new(db);

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    /// <summary>Aday stoklar: önce barkod/kod kesin eşleşmesi (ek barkod dahil), sonra ad/kod/barkod araması (en çok 12).</summary>
    public async Task<object> FindAsync(string? q, CancellationToken ct)
    {
        var text = q?.Trim();
        if (string.IsNullOrEmpty(text)) return new { Items = Array.Empty<object>() };
        if (text.Length > 100) return Fail("VALIDATION_ERROR", "Arama en fazla 100 karakter olabilir.");
        var items = new List<(long Id, string Code, string? Name, string? Barcode, string? Unit, bool Exact, bool Suggested)>();
        foreach (var s in await _reader.FindStockAsync(text, ct))
            items.Add((s.Id, s.Code, s.Name, s.Barcode, null, true, false));
        foreach (var h in await directory.SearchStocksAsync(text, 12, ct))
            if (items.All(x => x.Id != h.Entry.Id)) items.Add((h.Entry.Id, h.Entry.Code, h.Entry.Name, h.Entry.Barcode, h.Entry.Unit, h.Exact, h.Suggested));
        return new { Items = items.Take(12).Select(x => new { x.Id, x.Code, x.Name, x.Barcode, x.Unit, x.Exact, x.Suggested }).ToList() };
    }

    /// <summary>Stokun depo bazında güncel adedi ve geçtiği sayımlar.</summary>
    public async Task<object> DetailAsync(long id, CancellationToken ct)
    {
        var info = await _reader.ReadStockInfoAsync([id], ct);
        if (!info.TryGetValue(id, out var s)) return Fail("NOT_FOUND", "Stok bulunamadı.");
        var now = DateTime.Now;
        var balances = StockCalculator.BalancesByDepo(await _reader.ReadMovementsAsync([id], ct), now);
        var depots = await _reader.ReadDepotsAsync(ct);

        var tiles = new List<object>();
        var shown = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in depots.Names)
        {
            if (!shown.Add(name)) continue;
            tiles.Add(new { Name = name, Qty = balances.GetValueOrDefault(name), IsMain = string.Equals(name, depots.Main, StringComparison.OrdinalIgnoreCase) });
        }
        foreach (var (name, qty) in balances)   // DEPO tablosunda olmayan ama hareketi olan depo adları
            if (name.Length > 0 && shown.Add(name)) tiles.Add(new { Name = name, Qty = qty, IsMain = false });
        var unassigned = balances.GetValueOrDefault("");
        return new
        {
            Item = new { Id = id, s.Code, s.Name, s.Barcode, s.Unit },
            Depots = tiles,
            Unassigned = unassigned,
            Total = balances.Values.Sum(),
            AsOf = now.ToString("yyyy-MM-dd HH:mm"),
            Counts = store.ListStockCountOccurrences(id).Select(o => new { o.SessionId, o.Title, o.Depo, o.Status, Date = o.CreatedAt.ToString("yyyy-MM-dd"), o.Counted, o.Scans }).ToList(),
        };
    }
}
