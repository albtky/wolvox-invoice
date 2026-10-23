using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>
/// Stok sayımı için WOLVOX okumaları — yalnızca READ ONLY transaction (<see cref="WolvoxReadOnlyDb"/>); hiçbir yazma yok.
/// Şema: STOKHR, STOK, STOK_BARKOD, DEPO, AYAR, STOK_SAYIM_SONUC(_DT) (docs/stock-count-module.md §3, §8).
/// </summary>
public sealed class StockCountReader(WolvoxReadOnlyDb db)
{
    public sealed record StockCard(long Id, string Code, string? Name, string? Barcode);

    /// <summary>STOK_SAYIM_SONUC başlığı; <see cref="CostType"/> = MALIYET_TIPI, <see cref="Account"/> = HESAP ('$' / 'TL').</summary>
    public sealed record CountHeader(long Id, string? Depo, DateTime Date, int? CostType, string? Account, decimal? Total, string? Note);

    /// <summary>STOK_SAYIM_SONUC_DT satırı (BLMASKODU = fiş). Fark = sayılan − sistem bakiyesi.</summary>
    public sealed record CountLine(long Id, long CountId, long StockId, decimal? Env, decimal? Counted, decimal? Diff, decimal? UnitPrice, decimal? Total);

    public sealed record Depots(IReadOnlyList<string> Names, string? Main);

    /// <summary>DOUBLE PRECISION → decimal, tam hassasiyet (birim maliyet kıyası 4 haneye yuvarlanmaz); taşan uç değer null.</summary>
    private static decimal? Exact(FirebirdSql.Data.FirebirdClient.FbDataReader r, int i)
    {
        if (r.IsDBNull(i)) return null;
        var d = r.GetDouble(i);
        return Math.Abs(d) < 7e27 && !double.IsNaN(d) ? (decimal)d : null;
    }

    public async Task<Depots> ReadDepotsAsync(CancellationToken ct = default)
    {
        var names = await db.QueryAsync("SELECT TRIM(DEPO_ADI) FROM DEPO ORDER BY BLKODU", null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync(ct)) if (GetString(r, 0) is { Length: > 0 } n) list.Add(n);
            return list;
        }, ct);
        // AYAR.DEPO_ADI = ana depo (DEPO_KULLAN=1 iken); boş (NULL) depolu eski hareketler buna sayılabilir
        var main = await db.QueryAsync("SELECT FIRST 1 TRIM(DEPO_ADI) FROM AYAR", null,
            async r => await r.ReadAsync(ct) ? DepoScope.Normalize(GetString(r, 0)) : null, ct);
        return new Depots(names, main);
    }

    /// <summary>Stok koduyla, ana ya da ek barkodla bulur (kesin eşleşme; ad ile arama yok).</summary>
    public Task<List<StockCard>> FindStockAsync(string codeOrBarcode, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT FIRST 20 S.BLKODU, TRIM(S.STOKKODU), TRIM(S.STOK_ADI), TRIM(S.BARKODU)
            FROM STOK S
            WHERE S.STOKKODU = @c OR S.BARKODU = @c OR S.BLKODU IN (SELECT B.BLSTKODU FROM STOK_BARKOD B WHERE B.BARKODU = @c)
            ORDER BY S.BLKODU
            """, p => p.Add("@c", codeOrBarcode.Trim()), async r =>
        {
            var list = new List<StockCard>();
            while (await r.ReadAsync(ct)) list.Add(new StockCard(r.GetInt64(0), GetString(r, 1) ?? "", GetString(r, 2), GetString(r, 3)));
            return list;
        }, ct);

    public Task<StockCard?> GetStockAsync(long id, CancellationToken ct = default) =>
        db.QueryAsync("SELECT TRIM(STOKKODU), TRIM(STOK_ADI), TRIM(BARKODU) FROM STOK WHERE BLKODU = @id",
            p => p.Add("@id", id),
            async r => await r.ReadAsync(ct) ? new StockCard(id, GetString(r, 0) ?? "", GetString(r, 1), GetString(r, 2)) : null, ct);

    /// <summary>Sayım hareketine kopyalanan stok kartı alanları: <see cref="Unit"/> = STOK.BIRIMI (BIRIM_2), <see cref="MainStockCode"/> = STOK.ANA_STOKKODU.</summary>
    public sealed record StockInfo(string? Unit, string? MainStockCode, string Code = "", string? Name = null, string? Barcode = null);

    /// <summary>Stok kartı bilgileri (STOK.BIRIMI, ANA_STOKKODU, kod, ad, barkod). Kartı olmayan stok sözlükte yer almaz.</summary>
    public async Task<Dictionary<long, StockInfo>> ReadStockInfoAsync(IEnumerable<long> stockIds, CancellationToken ct = default)
    {
        var map = new Dictionary<long, StockInfo>();
        foreach (var chunk in stockIds.Distinct().Chunk(400))
            foreach (var (id, info) in await db.QueryAsync($"SELECT BLKODU, TRIM(BIRIMI), TRIM(ANA_STOKKODU), TRIM(STOKKODU), TRIM(STOK_ADI), TRIM(BARKODU) FROM STOK WHERE BLKODU IN ({string.Join(",", chunk)})", null, async r =>
            {
                var list = new List<(long, StockInfo)>();
                while (await r.ReadAsync(ct))
                    list.Add((r.GetInt64(0), new StockInfo(Blank(GetString(r, 1)), Blank(GetString(r, 2)), GetString(r, 3) ?? "", Blank(GetString(r, 4)), Blank(GetString(r, 5)))));
                return list;
            }, ct))
                map[id] = info;
        return map;
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s;

    /// <summary>SH (stok hareket evrak no) sayacı: FATURAFISSAYAC.SAYACTIPI='SH'; tek olmalı (001: BLKODU 13, 'SH' + 5 hane).</summary>
    public Task<List<long>> ReadShCounterIdsAsync(CancellationToken ct = default) =>
        db.QueryAsync("SELECT BLKODU FROM FATURAFISSAYAC WHERE SAYACTIPI = 'SH' ORDER BY BLKODU", null, async r =>
        {
            var list = new List<long>();
            while (await r.ReadAsync(ct)) list.Add(r.GetInt64(0));
            return list;
        }, ct);

    /// <summary>Verilen stokların silinmemiş (SILINDI=0) tüm hareketleri.</summary>
    public async Task<List<StockMovement>> ReadMovementsAsync(IEnumerable<long> stockIds, CancellationToken ct = default)
    {
        var all = new List<StockMovement>();
        foreach (var chunk in stockIds.Distinct().Chunk(400))
        {
            var ids = string.Join(",", chunk);   // long listesi; kullanıcı girdisi değil
            all.AddRange(await db.QueryAsync($"""
                SELECT BLKODU, BLSTKODU, TUTAR_TURU, TARIHI, DEPO_ADI, MIKTARI, KPB_TUTARI, KPB_GMIK, KPB_CMIK, DOVIZ_TUTARI, BLSAYIMKODU,
                       MALIYETE_EKLE, DEVIR, IADE
                FROM STOKHR
                WHERE BLSTKODU IN ({ids}) AND COALESCE(SILINDI, 0) = 0
                """, null, async r =>
            {
                var list = new List<StockMovement>();
                while (await r.ReadAsync(ct))
                    list.Add(new StockMovement(r.GetInt64(0), r.GetInt64(1), GetInt(r, 2) ?? 0, r.IsDBNull(3) ? DateTime.MinValue : r.GetDateTime(3),
                        DepoScope.Normalize(GetString(r, 4)), Exact(r, 5) ?? 0, Exact(r, 6) ?? 0, Exact(r, 7) ?? 0, Exact(r, 8) ?? 0,
                        Exact(r, 9), r.IsDBNull(10) || Convert.ToInt64(r.GetValue(10)) == 0 ? null : Convert.ToInt64(r.GetValue(10)),
                        GetInt(r, 11), GetInt(r, 12), GetInt(r, 13)));
                return list;
            }, ct));
        }
        return all;
    }

    /// <summary>Sayım fişleri; <paramref name="only"/> verilirse yalnız o fiş, yoksa en yeni <paramref name="last"/> fiş.</summary>
    public Task<List<CountHeader>> ReadCountHeadersAsync(long? only, int last, CancellationToken ct = default) =>
        db.QueryAsync($"""
            SELECT FIRST {Math.Clamp(last, 1, 1000)} BLKODU, TRIM(DEPO_ADI), ISLEM_TARIHI, MALIYET_TIPI, TRIM(HESAP), TOPLAM_TUTAR, TRIM(ACIKLAMA)
            FROM STOK_SAYIM_SONUC
            {(only is null ? "" : "WHERE BLKODU = @id")}
            ORDER BY BLKODU DESC
            """, only is null ? null : p => p.Add("@id", only.Value), async r =>
        {
            var list = new List<CountHeader>();
            while (await r.ReadAsync(ct))
                list.Add(new CountHeader(r.GetInt64(0), DepoScope.Normalize(GetString(r, 1)), r.GetDateTime(2), GetInt(r, 3),
                    GetString(r, 4), Exact(r, 5), GetString(r, 6)));
            return list;
        }, ct);

    public Task<List<CountLine>> ReadCountLinesAsync(long countId, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT BLKODU, BLMASKODU, BLSTKODU, MIKTARI_ENV, MIKTARI_SAYIM, MIKTARI_FARK, BIRIM_FIYATI, TOPLAM_TUTAR
            FROM STOK_SAYIM_SONUC_DT WHERE BLMASKODU = @id ORDER BY BLKODU
            """, p => p.Add("@id", countId), async r =>
        {
            var list = new List<CountLine>();
            while (await r.ReadAsync(ct))
                list.Add(new CountLine(r.GetInt64(0), r.GetInt64(1), r.GetInt64(2), Exact(r, 3), Exact(r, 4), Exact(r, 5), Exact(r, 6), Exact(r, 7)));
            return list;
        }, ct);
}
