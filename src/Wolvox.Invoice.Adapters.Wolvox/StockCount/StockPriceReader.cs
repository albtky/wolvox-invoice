using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>
/// "Fiyat gör": stok kartının satış fiyatı 1 (STOK_FIYAT: ALIS_SATIS = 2, FIYAT_NO = 1; WOLVOX'ta "SATIŞ FİYATI -1"). Salt okunur.
/// <see cref="Price"/> KDV HARİÇ fiyattır (kart yazımı da KDV hariç yazar, CardPlanBuilder); KDV dahil = hariç × (1 + oran).
/// Aynı kartta "SATIŞ FİYATI -1" birden çok satır olabilir (SPR1601026: eski boş TL satırı + $ 785 satırı); fiyatı DOLU olan satır, yoksa en yeni satır alınır.
/// <see cref="Currency"/>: "TL" ya da döviz simgesi (STOK_FIYAT.HESAP; KPB_MI 2 = döviz). Fiyat yoksa <see cref="Price"/> null.
/// </summary>
public sealed record StockPrice(long Id, string Code, string? Name, string? Barcode, string? Unit, decimal VatRate, string Currency, decimal? Price);

public sealed class StockPriceReader(WolvoxReadOnlyDb db)
{
    private static decimal? Exact(FirebirdSql.Data.FirebirdClient.FbDataReader r, int i)
    {
        if (r.IsDBNull(i)) return null;
        var d = r.GetDouble(i);
        return Math.Abs(d) < 7e27 && !double.IsNaN(d) ? (decimal)d : null;
    }

    public async Task<StockPrice?> ReadAsync(long stockId, CancellationToken ct = default)
    {
        var card = await db.QueryAsync("SELECT TRIM(STOKKODU), TRIM(STOK_ADI), TRIM(BARKODU), TRIM(BIRIMI), KDV_ORANI FROM STOK WHERE BLKODU = @id",
            p => p.Add("@id", stockId), async r => await r.ReadAsync(ct)
                ? (Code: GetString(r, 0) ?? "", Name: GetString(r, 1), Barcode: GetString(r, 2), Unit: GetString(r, 3), Vat: Exact(r, 4) ?? 0m)
                : default((string Code, string? Name, string? Barcode, string? Unit, decimal Vat)?), ct);
        if (card is null) return null;
        var price = await db.QueryAsync("""
            SELECT FIRST 1 FIYATI, TRIM(HESAP), KPB_MI FROM STOK_FIYAT
            WHERE BLSTKODU = @id AND ALIS_SATIS = 2 AND FIYAT_NO = 1
            ORDER BY CASE WHEN COALESCE(FIYATI, 0) <> 0 THEN 0 ELSE 1 END, BLKODU DESC
            """, p => p.Add("@id", stockId), async r =>
        {
            if (!await r.ReadAsync(ct)) return ((decimal?)null, "TL");
            var fx = (GetInt(r, 2) ?? 1) == 2;
            var hesap = GetString(r, 1);
            return (Exact(r, 0), fx ? (string.IsNullOrWhiteSpace(hesap) ? "$" : hesap!) : "TL");
        }, ct);
        return new StockPrice(stockId, card.Value.Code, card.Value.Name, card.Value.Barcode, card.Value.Unit, card.Value.Vat, price.Item2, price.Item1);
    }
}
