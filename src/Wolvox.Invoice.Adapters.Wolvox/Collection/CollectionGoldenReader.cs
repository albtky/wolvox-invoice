using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.Collection;

/// <summary>
/// WOLVOX'un kaydettiği bir cari tahsilat/tediye hareketini (CARIHR + bağlı KASAHR) olduğu gibi okur (READ ONLY).
/// Referans karşılaştırması (<see cref="PlanComparer"/>) ve yazım sonrası geri okuma doğrulaması için.
/// </summary>
public sealed class CollectionGoldenReader(WolvoxReadOnlyDb db)
{
    public async Task<GoldenInvoiceReader.GoldenInvoice> ReadAsync(long carihrId, CancellationToken ct = default)
    {
        var tables = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var (table, sql) in new[]
        {
            ("CARIHR", "SELECT * FROM CARIHR WHERE BLKODU = @v"),
            ("KASAHR", "SELECT * FROM KASAHR WHERE BLCHKODU = @v ORDER BY BLKODU"),
        })
            tables[table] = await db.QueryAsync(sql, p => p.Add("@v", carihrId), async r =>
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
        if (tables["CARIHR"].Count == 0) throw new InvalidOperationException($"Cari hareket {carihrId} bulunamadı.");
        return new GoldenInvoiceReader.GoldenInvoice(carihrId, tables);
    }

    /// <summary>EVRAK_NO'dan sayaç değeri (SAYAC#1): ön/son ek atılır.</summary>
    public static Dictionary<string, long> CounterAliases(GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        var no = (golden.Tables["CARIHR"][0].GetValueOrDefault("EVRAK_NO") as string)?.Trim();
        if (no is null) return map;
        var core = no;
        if (counter.Prefix is { } p && core.StartsWith(p, StringComparison.Ordinal)) core = core[p.Length..];
        if (counter.Suffix is { } s && core.EndsWith(s, StringComparison.Ordinal)) core = core[..^s.Length];
        if (long.TryParse(core, out var v)) map[CollectionPlanBuilder.CounterAlias] = v;
        return map;
    }

    /// <summary>Plan ↔ yazılan/referans kayıt karşılaştırması.</summary>
    public static IReadOnlyList<ColumnResult> Compare(WritePlan plan, GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter) =>
        PlanComparer.Compare(plan, golden, counter, CounterAliases(golden, counter));
}
