using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.Bank;

/// <summary>
/// WOLVOX'un kaydettiği banka / yalnız-cari hareketini olduğu gibi okur (READ ONLY): CARIHR + ona bağlı BANKAHR (BAG_NO = 'CH' + CARIHR.BLKODU).
/// Referans karşılaştırması ve yazım sonrası geri okuma doğrulaması için.
/// </summary>
public sealed class BankGoldenReader(WolvoxReadOnlyDb db)
{
    public async Task<GoldenInvoiceReader.GoldenInvoice> ReadAsync(long carihrId, CancellationToken ct = default)
    {
        var tables = new Dictionary<string, List<Dictionary<string, object?>>>();
        foreach (var (table, sql, arg) in new (string, string, object)[]
        {
            ("CARIHR", "SELECT * FROM CARIHR WHERE BLKODU = @v", carihrId),
            ("BANKAHR", "SELECT * FROM BANKAHR WHERE BAG_NO = @v ORDER BY BLKODU", "CH" + carihrId),
        })
            tables[table] = await db.QueryAsync(sql, p => p.Add("@v", arg), async r =>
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

    public static Dictionary<string, long> CounterAliases(GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        var no = (golden.Tables["CARIHR"][0].GetValueOrDefault("EVRAK_NO") as string)?.Trim();
        if (no is null) return map;
        var core = no;
        if (counter.Prefix is { } p && core.StartsWith(p, StringComparison.Ordinal)) core = core[p.Length..];
        if (counter.Suffix is { } s && core.EndsWith(s, StringComparison.Ordinal)) core = core[..^s.Length];
        if (long.TryParse(core, out var v)) map[BankPlanBuilder.CounterAlias] = v;
        return map;
    }

    public static IReadOnlyList<ColumnResult> Compare(WritePlan plan, GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter) =>
        PlanComparer.Compare(plan, golden, counter, CounterAliases(golden, counter));
}
