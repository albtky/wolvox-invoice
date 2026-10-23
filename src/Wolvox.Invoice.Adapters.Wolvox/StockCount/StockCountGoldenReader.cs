using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>
/// WOLVOX'un kaydettiği bir sayım fişini (başlık + satırlar + bağlı stok hareketleri) olduğu gibi okur (READ ONLY).
/// Referans karşılaştırması (<see cref="PlanComparer"/>) ve yazım sonrası geri okuma doğrulaması için.
/// Tablolar: STOK_SAYIM_SONUC (BLKODU), STOK_SAYIM_SONUC_DT (BLMASKODU), STOKHR (BLSAYIMKODU); satırlar BLKODU sırasıyla.
/// </summary>
public sealed class StockCountGoldenReader(WolvoxReadOnlyDb db)
{
    public const string HeaderTable = "STOK_SAYIM_SONUC", LineTable = "STOK_SAYIM_SONUC_DT", MovementTable = "STOKHR";

    public async Task<GoldenInvoiceReader.GoldenInvoice> ReadAsync(long countId, CancellationToken ct = default)
    {
        var tables = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var (table, sql) in new[]
        {
            (HeaderTable, "SELECT * FROM STOK_SAYIM_SONUC WHERE BLKODU = @v"),
            (LineTable, "SELECT * FROM STOK_SAYIM_SONUC_DT WHERE BLMASKODU = @v ORDER BY BLKODU"),
            (MovementTable, "SELECT * FROM STOKHR WHERE BLSAYIMKODU = @v ORDER BY BLKODU"),
        })
            tables[table] = await db.QueryAsync(sql, p => p.Add("@v", countId), async r =>
            {
                var list = new List<Dictionary<string, object?>>();
                while (await r.ReadAsync(ct))
                {
                    var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                    for (var i = 0; i < r.FieldCount; i++) row[r.GetName(i).Trim()] = r.IsDBNull(i) ? null : r.GetValue(i);
                    list.Add(row);
                }
                return list;
            }, ct);
        if (tables[HeaderTable].Count == 0) throw new InvalidOperationException($"Sayım fişi {countId} bulunamadı.");
        return new GoldenInvoiceReader.GoldenInvoice(countId, tables);
    }

    /// <summary>Sayım tablolarıyla ilgili generator'lar ve tetikleyiciler (ad + kaynak): yazma planı için keşif.</summary>
    public async Task<(List<string> Generators, List<(string Name, string Table, int Type, bool Inactive, string? Source)> Triggers)> ReadSchemaInfoAsync(CancellationToken ct = default)
    {
        var gens = await db.QueryAsync("""
            SELECT TRIM(RDB$GENERATOR_NAME) FROM RDB$GENERATORS
            WHERE COALESCE(RDB$SYSTEM_FLAG, 0) = 0
              AND (RDB$GENERATOR_NAME CONTAINING 'SAYIM' OR RDB$GENERATOR_NAME STARTING WITH 'SAYAC_SH' OR RDB$GENERATOR_NAME = 'STOKHR_GEN')
            ORDER BY 1
            """, null, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync(ct)) list.Add(r.GetString(0));
            return list;
        }, ct);
        var trg = await db.QueryAsync("""
            SELECT TRIM(RDB$TRIGGER_NAME), TRIM(RDB$RELATION_NAME), RDB$TRIGGER_TYPE, RDB$TRIGGER_INACTIVE, RDB$TRIGGER_SOURCE
            FROM RDB$TRIGGERS
            WHERE RDB$RELATION_NAME IN ('STOK_SAYIM_SONUC', 'STOK_SAYIM_SONUC_DT', 'STOKHR') AND COALESCE(RDB$SYSTEM_FLAG, 0) = 0
            ORDER BY RDB$RELATION_NAME, RDB$TRIGGER_TYPE, RDB$TRIGGER_SEQUENCE
            """, null, async r =>
        {
            var list = new List<(string, string, int, bool, string?)>();
            while (await r.ReadAsync(ct))
                list.Add((r.GetString(0), r.GetString(1), Convert.ToInt32(r.GetValue(2)), !r.IsDBNull(3) && Convert.ToInt32(r.GetValue(3)) != 0,
                    r.IsDBNull(4) ? null : Convert.ToString(r.GetValue(4))));
            return list;
        }, ct);
        return (gens, trg);
    }
}
