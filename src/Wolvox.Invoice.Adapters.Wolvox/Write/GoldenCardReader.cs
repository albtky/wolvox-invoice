namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>
/// WOLVOX'ta açılmış bir cari / stok kartının satırlarını okur (READ ONLY; referans karşılaştırması ve yazım sonrası doğrulama).
/// Stok: STOK + STOK_FIYAT (fiyat satırları ALIS_SATIS, FIYAT_NO sırasıyla).
/// </summary>
public sealed class GoldenCardReader(WolvoxReadOnlyDb db)
{
    public Task<GoldenInvoiceReader.GoldenInvoice> ReadCustomerAsync(long id, CancellationToken ct = default) =>
        ReadAsync(id, ct, ("CARI", "SELECT * FROM CARI WHERE BLKODU = @v"));

    public Task<GoldenInvoiceReader.GoldenInvoice> ReadStockAsync(long id, CancellationToken ct = default) =>
        ReadAsync(id, ct,
            ("STOK", "SELECT * FROM STOK WHERE BLKODU = @v"),
            ("STOK_FIYAT", "SELECT * FROM STOK_FIYAT WHERE BLSTKODU = @v ORDER BY ALIS_SATIS, FIYAT_NO, BLKODU"));

    private async Task<GoldenInvoiceReader.GoldenInvoice> ReadAsync(long id, CancellationToken ct, params (string Table, string Sql)[] queries)
    {
        var tables = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var (table, sql) in queries)
            tables[table] = await db.QueryAsync(sql, p => p.Add("@v", id), async r =>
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
        if (tables[queries[0].Table].Count == 0) throw new InvalidOperationException($"{queries[0].Table} {id} bulunamadı.");
        return new GoldenInvoiceReader.GoldenInvoice(id, tables);
    }
}
