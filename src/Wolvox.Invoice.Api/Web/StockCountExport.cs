using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Tek sayımın Excel dökümü: oturumdaki ürünler (stok kodu, barkod, ad, sayılan adet, okutma sayısı). Saf fonksiyon (DB'ye erişmez).
/// Sütun başlıkları <see cref="StockCountImport"/> ile aynıdır: indirilen dosya düzenlenip aynı sayıma (ya da başka bir sayıma) geri yüklenebilir.
/// Ürün adı ve barkod, sayımın tuttuğu kopyadır; WOLVOX bakiyesi ve fark bu dosyada yoktur (önizlemede anlık hesaplanır).
/// </summary>
public static class StockCountExport
{
    public const string SheetName = "Sayım";
    public static readonly string[] Headers = ["Stok kodu", "Barkod", "Ürün adı", "Sayılan adet", "Okutma sayısı"];

    public static byte[] Build(IReadOnlyList<StockCountItem> items) =>
        SimpleXlsx.Write(SheetName, Headers,
            items.OrderBy(i => i.StockCode, StringComparer.Ordinal)
                .Select(i => (IReadOnlyList<object?>)new object?[] { i.StockCode, i.Barcode, i.StockName, new SimpleXlsx.Plain(i.Counted), i.Scans }),
            [18, 22, 52, 14, 14]);

    /// <summary>"sayim-başlık-yyyyMMdd-HHmm.xlsx" (başlıktan yalnızca harf/rakam).</summary>
    public static string FileName(StockCountSession s, DateTimeOffset now)
    {
        var slug = new string(s.Title.Where(char.IsAsciiLetterOrDigit).ToArray()).ToLowerInvariant();
        if (slug.Length > 30) slug = slug[..30];
        return $"sayim-{(slug.Length == 0 ? "liste" : slug)}-{now.ToLocalTime():yyyyMMdd-HHmm}.xlsx";
    }
}
