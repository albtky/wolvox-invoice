using System.Text.Json;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>
/// WOLVOX'un kendi kaydettiği referans faturalarda açıkça 0 veya '' yazılan kolonlar.
/// Plan bu kolonları doldurmuyorsa yazıcı aynı değeri yazar; böylece NULL ile 0 farkı yüzünden
/// WOLVOX sorgularında (ör. SILINDI = 0) fatura görünmez olmaz.
/// Profil `capture-defaults` ile referans faturalardan üretilir ve config/ altında saklanır.
/// </summary>
public sealed class DefaultValueProfile
{
    /// <summary>tablo → (kolon → "0" veya "")</summary>
    public Dictionary<string, Dictionary<string, string>> Tables { get; set; } = new(StringComparer.Ordinal);
    public List<long> SourceInvoices { get; set; } = new();

    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    public static DefaultValueProfile Capture(IEnumerable<GoldenInvoiceReader.GoldenInvoice> references)
    {
        var p = new DefaultValueProfile();
        foreach (var g in references)
        {
            p.SourceInvoices.Add(g.Id);
            foreach (var (table, rows) in g.Tables)
            {
                if (!p.Tables.TryGetValue(table, out var cols)) p.Tables[table] = cols = new(StringComparer.Ordinal);
                foreach (var row in rows)
                    foreach (var (col, val) in row)
                    {
                        var z = val switch
                        {
                            string s when s.Length == 0 => "",
                            short or int or long when Convert.ToInt64(val) == 0 => "0",
                            double d when d == 0 => "0",
                            decimal m when m == 0 => "0",
                            _ => null,
                        };
                        if (z is not null) cols[col] = z;
                    }
            }
        }
        return p;
    }

    public void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        File.WriteAllText(path, JsonSerializer.Serialize(this, Json));
    }

    public static DefaultValueProfile Load(string path) =>
        JsonSerializer.Deserialize<DefaultValueProfile>(File.ReadAllText(path), Json)
        ?? throw new InvalidOperationException($"Profil okunamadı: {path}");

    /// <summary>Planın doldurmadığı profil kolonlarını ekler; eklenen kolon sayısını döner.</summary>
    public int Apply(WritePlan plan)
    {
        var added = 0;
        foreach (var row in plan.Rows)
        {
            if (!Tables.TryGetValue(row.Table, out var cols)) continue;
            PlanComparer.TriggerColumns.TryGetValue(row.Table, out var triggerCols);
            foreach (var (col, z) in cols)
            {
                // trigger'ın doldurduğu kolonlara dokunma (ör. CARIHR.DVZ_BTUT2, STOKHR.KPB_CMIK_M)
                if (row.Columns.ContainsKey(col) || triggerCols?.Contains(col) == true) continue;
                row.Set(col, z == "" ? new Literal("") : new Literal(0));
                added++;
            }
        }
        return added;
    }
}
