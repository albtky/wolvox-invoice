namespace Wolvox.Invoice.Core.StockCount;

public static class StockCountStatus
{
    /// <summary>Barkod okutulabilir, sayılar değiştirilebilir.</summary>
    public const string Open = "OPEN";

    /// <summary>İptal edildi (kayıt silinmez: iz). WOLVOX'a hiçbir şey yazılmamıştı.</summary>
    public const string Cancelled = "CANCELLED";

    /// <summary>WOLVOX'a yazım sürüyor ya da yazım sırasında beklenmedik biçimde kesildi; ikinci yazıma izin verilmez (elle kontrol gerekir).</summary>
    public const string Posting = "POSTING";

    /// <summary>WOLVOX'a işlendi (<see cref="StockCountSession.WolvoxCountId"/> = STOK_SAYIM_SONUC.BLKODU); değiştirilemez.</summary>
    public const string Posted = "POSTED";
}

/// <summary>
/// Stok sayım oturumu: bir depo için okutulan ürünler ve sayılan adetler. Entegrasyonun kendi SQLite deposunda, şirket başına;
/// WOLVOX'a yazmaz (stok güncelleme ayrı, açık onaylı aşamadır).
/// </summary>
public sealed record StockCountSession(
    string Id, string Title, string Depo, string Status, string CreatedBy, DateTimeOffset CreatedAt, DateTimeOffset UpdatedAt,
    int ItemCount = 0, decimal TotalCounted = 0m, long? WolvoxCountId = null, DateTimeOffset? PostedAt = null, string? PostDetail = null,
    string? ReversalOf = null, string? ReversedBy = null);

/// <summary>Oturumdaki bir stok: <see cref="Counted"/> = şu ana kadar sayılan toplam adet, <see cref="Scans"/> = okutma sayısı.</summary>
public sealed record StockCountItem(
    string SessionId, long StockId, string StockCode, string? StockName, string? Barcode, decimal Counted, int Scans,
    DateTimeOffset UpdatedAt, string? UpdatedBy);
