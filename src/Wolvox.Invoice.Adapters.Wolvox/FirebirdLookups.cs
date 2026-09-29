using FirebirdSql.Data.FirebirdClient;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Stock;

namespace Wolvox.Invoice.Adapters.Wolvox;

/// <summary>CARI tablosunda salt okunur arama. Kolonlar docs/wolvox-schema.md ile doğrulandı.</summary>
public sealed class FirebirdCustomerLookup(WolvoxReadOnlyDb db) : ICustomerLookup
{
    private const string Select = """
        SELECT BLKODU, CARIKODU, TICARI_UNVANI, ADI, SOYADI, VERGI_NO, TC_KIMLIK_NO, EFATURA_KULLAN,
               IIF((COALESCE(ISKONTO, 0) = 1 AND COALESCE(ISKONTO_ORAN, 0) <> 0)
                   OR (COALESCE(ISK1_KULLAN, 0) = 1 AND COALESCE(ISK1_ORAN, 0) <> 0)
                   OR (COALESCE(ISK2_KULLAN, 0) = 1 AND COALESCE(ISK2_ORAN, 0) <> 0)
                   OR (COALESCE(ISK3_KULLAN, 0) = 1 AND COALESCE(ISK3_ORAN, 0) <> 0), 1, 0)
        FROM CARI
        WHERE COALESCE(SILINDI, 0) = 0 AND COALESCE(AKTIF, 1) = 1 AND
        """;

    public Task<IReadOnlyList<CustomerRecord>> FindByTaxNumberAsync(string vkn, CancellationToken ct = default) =>
        Find(Select + " VERGI_NO = @v", vkn, ct);

    public Task<IReadOnlyList<CustomerRecord>> FindByTcNumberAsync(string tckn, CancellationToken ct = default) =>
        Find(Select + " (TC_KIMLIK_NO = @v OR VERGI_NO = @v)", tckn, ct);

    public Task<IReadOnlyList<CustomerRecord>> FindByCodeAsync(string code, CancellationToken ct = default) =>
        Find(Select + " CARIKODU = @v", code, ct);

    private Task<IReadOnlyList<CustomerRecord>> Find(string sql, string value, CancellationToken ct) =>
        db.QueryAsync<IReadOnlyList<CustomerRecord>>(sql + " ORDER BY BLKODU", p => p.Add("@v", value), async r =>
        {
            var list = new List<CustomerRecord>();
            while (await r.ReadAsync(ct))
            {
                var unvan = WolvoxReadOnlyDb.GetString(r, 2);
                var adSoyad = string.Join(' ', new[] { WolvoxReadOnlyDb.GetString(r, 3), WolvoxReadOnlyDb.GetString(r, 4) }
                    .Where(s => !string.IsNullOrWhiteSpace(s)));
                list.Add(new CustomerRecord(
                    r.GetInt64(0),
                    WolvoxReadOnlyDb.GetString(r, 1) ?? "",
                    !string.IsNullOrWhiteSpace(unvan) ? unvan : adSoyad,
                    WolvoxReadOnlyDb.GetString(r, 5),
                    WolvoxReadOnlyDb.GetString(r, 6),
                    WolvoxReadOnlyDb.GetInt(r, 7),
                    WolvoxReadOnlyDb.GetInt(r, 8) == 1));
            }
            return list;
        }, ct);
}

/// <summary>STOK tablosunda salt okunur arama (STOKKODU UNIQUE).</summary>
public sealed class FirebirdStockLookup(WolvoxReadOnlyDb db) : IStockLookup
{
    private const int BatchSize = 200;

    public async Task<IReadOnlyDictionary<string, StockRecord>> FindByCodesAsync(IReadOnlyCollection<string> codes, CancellationToken ct = default)
    {
        var result = new Dictionary<string, StockRecord>(StringComparer.Ordinal);
        foreach (var batch in codes.Distinct(StringComparer.Ordinal).Chunk(BatchSize))
        {
            var names = batch.Select((_, i) => $"@c{i}").ToArray();
            var sql = $"SELECT BLKODU, STOKKODU, STOK_ADI, BIRIMI, KDV_ORANI, AKTIF FROM STOK WHERE STOKKODU IN ({string.Join(", ", names)})";
            await db.QueryAsync(sql, p => { for (var i = 0; i < batch.Length; i++) p.Add(names[i], batch[i]); }, async r =>
            {
                while (await r.ReadAsync(ct))
                {
                    var code = WolvoxReadOnlyDb.GetString(r, 1) ?? "";
                    result[code] = new StockRecord(
                        r.GetInt64(0), code,
                        WolvoxReadOnlyDb.GetString(r, 2) ?? "",
                        WolvoxReadOnlyDb.GetString(r, 3),
                        WolvoxReadOnlyDb.GetDecimalFromDouble(r, 4),
                        (WolvoxReadOnlyDb.GetInt(r, 5) ?? 1) == 1);
                }
                return 0;
            }, ct);
        }
        return result;
    }
}
