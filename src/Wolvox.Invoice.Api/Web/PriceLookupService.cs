using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.StockCount;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// "Fiyat gör": barkod / stok kodu okut, stok kartının satış fiyatı 1'i (STOK_FIYAT, KDV hariç) KDV hariç ve KDV dahil göster.
/// Döviz fiyatlı kartta ($) döviz tutarı döner; TL karşılığını arayüz TCMB satış kuruyla gösterir. WOLVOX SALT OKUNUR; hiçbir şey yazılmaz.
/// </summary>
public sealed class PriceLookupService(WolvoxReadOnlyDb db)
{
    private readonly StockCountReader _stocks = new(db);
    private readonly StockPriceReader _prices = new(db);

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    private static object Dto(StockPrice p) => new
    {
        p.Code, p.Name, p.Barcode, p.Unit, VatPercent = p.VatRate, p.Currency,
        PriceExcl = p.Price,
        PriceIncl = p.Price is { } x ? Math.Round(x * (1 + p.VatRate / 100m), 4, MidpointRounding.AwayFromZero) : (decimal?)null,
    };

    /// <summary>Barkod (ana/ek) ya da stok kodu kesin eşleşmesi. Bulunamazsa STOCK_NOT_FOUND; birden çok stok varsa adaylar döner.</summary>
    public async Task<object> LookupAsync(string? code, CancellationToken ct)
    {
        var c = code?.Trim();
        if (string.IsNullOrEmpty(c) || c.Length > 100) return Fail("VALIDATION_ERROR", "Barkod ya da stok kodu gerekli (en fazla 100 karakter).");
        var found = await _stocks.FindStockAsync(c, ct);
        if (found.Count == 0) return Fail("STOCK_NOT_FOUND", $"Stok bulunamadı: {c}");
        if (found.Count > 1)
            return new { ErrorCode = "AMBIGUOUS_STOCK", Errors = new[] { "Bu barkod/kod birden fazla stoğa ait; birini seçin." }, Candidates = found.Select(s => new { s.Code, s.Name, s.Barcode }) };
        var price = await _prices.ReadAsync(found[0].Id, ct);
        return price is null ? Fail("STOCK_NOT_FOUND", $"Stok bulunamadı: {c}") : new { Item = Dto(price) };
    }
}
