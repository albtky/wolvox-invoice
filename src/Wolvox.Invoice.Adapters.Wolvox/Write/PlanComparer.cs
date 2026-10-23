using System.Globalization;
using System.Text;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Lifecycle: faturanın sonradan düzenlenmesi/iptali/silinmesiyle değişen alanlar (planın konusu değil).</summary>
public enum ColumnVerdict { Match, Mismatch, MissingInPlan, ExtraInPlan, TriggerSet, Lifecycle }

public sealed record ColumnResult(string Table, int RowIndex, string Column, ColumnVerdict Verdict, string? Plan, string? Golden);

/// <summary>
/// Planı, WOLVOX'un kendi kaydettiği referans faturayla kolon kolon karşılaştırır.
/// Plan içindeki generator takma adları referansın gerçek ID'leriyle çözülür; böylece FATURA_NO,
/// ENTEGRASYON, BLFTKODU gibi türetilmiş değerler de doğrulanır.
/// NULL, boş string ve 0 eşdeğer kabul edilir (WOLVOX çoğu alanı NULL/0 bırakıyor).
/// </summary>
public static class PlanComparer
{
    /// <summary>Trigger'ların doldurduğu kolonlar: planın yazmaması beklenir.</summary>
    public static readonly IReadOnlyDictionary<string, HashSet<string>> TriggerColumns = new Dictionary<string, HashSet<string>>
    {
        ["STOKHR"] = new() { "KPB_CMIK_M", "KPB_CFYT_M", "KPB_GMIK_M", "KPB_GFYT_M", "DVZ_CMIK_M", "DVZ_CFYT_M", "DVZ_GMIK_M", "DVZ_GFYT_M" },
        ["CARIHR"] = new() { "DVZ_BTUT2", "DVZ_ATUT2", "DOVIZ_ALIS2", "DOVIZ_SATIS2", "DOVIZ_BIRIMI2" },
        ["STOK_FIYAT"] = new() { "FIYAT_DEG_TARIHI" },   // STOK_FIYAT_INSERT / STOK_FIYATUPDATE
    };

    /// <summary>Düzenleme / iptal / silme ile değişen kolonlar (her tabloda).</summary>
    private static readonly HashSet<string> LifecycleColumns = new(StringComparer.Ordinal)
    {
        "DEGISTIREN", "DEGISTIRME_TARIHI", "SILINDI", "IPTAL",
    };

    /// <param name="extraAliases">Çözümlenemeyen takma adlar için ek değerler (ör. sayım hareketlerinin SH sayaç değerleri: SAYAC#1 → 8260).</param>
    public static IReadOnlyList<ColumnResult> Compare(WritePlan plan, GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter,
        IReadOnlyDictionary<string, long>? extraAliases = null)
    {
        var aliasValues = ResolveAliases(plan, golden, counter);
        if (extraAliases is not null) foreach (var (k, v) in extraAliases) aliasValues[k] = v;
        var results = new List<ColumnResult>();

        foreach (var table in golden.Tables.Keys.Union(plan.Rows.Select(r => r.Table)).Distinct())
        {
            var planRows = plan.RowsOf(table).ToList();
            var goldRows = golden.Tables.TryGetValue(table, out var g) ? g : new();
            var n = Math.Max(planRows.Count, goldRows.Count);
            for (var i = 0; i < n; i++)
            {
                var pr = i < planRows.Count ? planRows[i] : null;
                var gr = i < goldRows.Count ? goldRows[i] : null;
                var columns = new SortedSet<string>(StringComparer.Ordinal);
                if (pr is not null) columns.UnionWith(pr.Columns.Keys);
                if (gr is not null) columns.UnionWith(gr.Where(kv => !IsEmpty(kv.Value)).Select(kv => kv.Key));

                foreach (var col in columns)
                {
                    object? pv = pr is not null && pr.Columns.TryGetValue(col, out var v) ? Resolve(v, aliasValues) : null;
                    object? gv = gr is not null && gr.TryGetValue(col, out var x) ? x : null;
                    var hasPlan = pr is not null && pr.Columns.ContainsKey(col);

                    ColumnVerdict verdict;
                    if (!hasPlan && !IsEmpty(gv) && TriggerColumns.TryGetValue(table, out var tc) && tc.Contains(col))
                        verdict = ColumnVerdict.TriggerSet;
                    else if (LifecycleColumns.Contains(col) && !IsEmpty(gv) && !ValuesEqual(pv, gv))
                        verdict = ColumnVerdict.Lifecycle;
                    else if (IsEmpty(pv) && IsEmpty(gv))
                        verdict = ColumnVerdict.Match;
                    else if (IsEmpty(pv))
                        verdict = ColumnVerdict.MissingInPlan;
                    else if (IsEmpty(gv))
                        verdict = ColumnVerdict.ExtraInPlan;
                    else
                        verdict = ValuesEqual(pv, gv) ? ColumnVerdict.Match : ColumnVerdict.Mismatch;

                    results.Add(new ColumnResult(table, i + 1, col, verdict, Show(pv), Show(gv)));
                }
            }
        }
        return results;
    }

    public static string ToMarkdown(IReadOnlyList<ColumnResult> results, long goldenId, IEnumerable<string> warnings)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Yazma planı ↔ WOLVOX referans fatura {goldenId}");
        sb.AppendLine();
        sb.AppendLine("Plan, referans faturanın ID'leri ve generator değerleriyle çözümlendi. NULL / boş / 0 eşdeğer kabul edildi.");
        sb.AppendLine();
        sb.AppendLine("| Tablo | Satır | Eşleşen | Farklı | Planda eksik | Planda fazla | Trigger doldurur | Düzenleme/silme |");
        sb.AppendLine("|---|---|---|---|---|---|---|---|");
        foreach (var grp in results.GroupBy(r => (r.Table, r.RowIndex)))
        {
            int C(ColumnVerdict v) => grp.Count(r => r.Verdict == v);
            sb.AppendLine($"| {grp.Key.Table} | {grp.Key.RowIndex} | {C(ColumnVerdict.Match)} | {C(ColumnVerdict.Mismatch)} | {C(ColumnVerdict.MissingInPlan)} | {C(ColumnVerdict.ExtraInPlan)} | {C(ColumnVerdict.TriggerSet)} | {C(ColumnVerdict.Lifecycle)} |");
        }
        var lifecycle = results.Where(r => r.Verdict == ColumnVerdict.Lifecycle).ToList();
        if (lifecycle.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Not: referans fatura sonradan düzenlenmiş/iptal edilmiş/silinmiş ({string.Join(", ", lifecycle.Select(r => r.Column).Distinct())}).");
        }
        var w = warnings.ToList();
        if (w.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine("## Plan uyarıları");
            foreach (var x in w) sb.AppendLine($"- {x}");
        }
        var problems = results.Where(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan).ToList();
        sb.AppendLine();
        sb.AppendLine("## Farklar");
        sb.AppendLine();
        if (problems.Count == 0) { sb.AppendLine("Fark yok."); return sb.ToString(); }
        sb.AppendLine("| Tablo | Satır | Kolon | Durum | Plan | WOLVOX |");
        sb.AppendLine("|---|---|---|---|---|---|");
        foreach (var r in problems)
            sb.AppendLine($"| {r.Table} | {r.RowIndex} | {r.Column} | {r.Verdict} | `{r.Plan ?? "∅"}` | `{r.Golden ?? "∅"}` |");
        return sb.ToString();
    }

    private static Dictionary<string, long> ResolveAliases(WritePlan plan, GoldenInvoiceReader.GoldenInvoice golden, InvoiceCounter counter)
    {
        var map = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var table in golden.Tables.Keys)
        {
            var planRows = plan.RowsOf(table).ToList();
            var goldRows = golden.Tables[table];
            for (var i = 0; i < Math.Min(planRows.Count, goldRows.Count); i++)
                if (goldRows[i].TryGetValue("BLKODU", out var id) && id is not null)
                    map[planRows[i].Alias] = Convert.ToInt64(id, CultureInfo.InvariantCulture);
        }
        // Sayaç değeri: referansın FATURA_NO'sundan (kartta CARIKODU / STOKKODU'ndan) ön/son ek atılarak
        string? source;
        if (golden.Tables.TryGetValue("FATURA", out var inv) && inv.Count > 0)
        {
            var no = inv[0].TryGetValue("FATURA_NO", out var fn) ? (fn as string)?.Trim() : null;
            var erpNo = inv[0].TryGetValue("FATURA_NO_ERP", out var en) ? (en as string)?.Trim() : null;
            source = string.IsNullOrEmpty(erpNo) ? no : erpNo; // e-belge gönderildiyse ERP numarası FATURA_NO_ERP'de
        }
        else
            source = (golden.Tables.TryGetValue("CARI", out var cari) && cari.Count > 0 ? cari[0].GetValueOrDefault("CARIKODU")
                : golden.Tables.TryGetValue("STOK", out var stok) && stok.Count > 0 ? stok[0].GetValueOrDefault("STOKKODU") : null) is string code
                ? code.Trim() : null;
        if (source is not null)
        {
            var core = source;
            if (counter.Prefix is { } p && core.StartsWith(p, StringComparison.Ordinal)) core = core[p.Length..];
            if (counter.Suffix is { } s && core.EndsWith(s, StringComparison.Ordinal)) core = core[..^s.Length];
            if (long.TryParse(core, out var n)) map[InvoicePlanBuilder.CounterAlias] = n;
        }
        return map;
    }

    private static object? Resolve(PlanValue v, IReadOnlyDictionary<string, long> aliases) => v switch
    {
        Literal l => l.Value,
        GeneratorValue g => aliases.TryGetValue(g.Alias, out var id) ? id : null,
        DerivedValue d => aliases.TryGetValue(d.SourceAlias, out var id) ? d.Compute(id) : null,
        _ => null,
    };

    private static bool IsEmpty(object? v) => v switch
    {
        null => true,
        string s => string.IsNullOrWhiteSpace(s),
        byte[] b => b.Length == 0,
        _ when TryNumber(v, out var d) => d == 0,
        _ => false,
    };

    private static bool ValuesEqual(object? a, object? b)
    {
        if (TryNumber(a, out var x) && TryNumber(b, out var y))
        {
            // WOLVOX DOUBLE saklıyor: göreli 1e-12 tolerans
            var tol = Math.Max(1m, Math.Max(Math.Abs(x), Math.Abs(y))) * 0.000000000001m;
            return Math.Abs(x - y) <= tol;
        }
        if (a is DateTime da && b is DateTime db) return Math.Abs((da - db).TotalMilliseconds) < 1;
        return string.Equals(Show(a), Show(b), StringComparison.Ordinal);
    }

    private static bool TryNumber(object? v, out decimal d)
    {
        switch (v)
        {
            case decimal m: d = m; return true;
            case double x when !double.IsNaN(x) && !double.IsInfinity(x): d = (decimal)x; return true;
            case float f: d = (decimal)f; return true;
            case int i: d = i; return true;
            case long l: d = l; return true;
            case short s: d = s; return true;
            default: d = 0; return false;
        }
    }

    private static string? Show(object? v) => v switch
    {
        null => null,
        string s => s.TrimEnd(),
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffff", CultureInfo.InvariantCulture),
        byte[] b => $"<{b.Length} byte: {Convert.ToHexString(b)}>",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString(),
    };
}
