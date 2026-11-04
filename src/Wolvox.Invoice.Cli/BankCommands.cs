using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Bank;
using Wolvox.Invoice.Adapters.Wolvox.Collection;
using Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>
/// Banka modülü Faz 2 doğrulaması (docs/bank-module.md §4). SALT OKUNUR: <c>bank-capture-defaults</c> yalnızca config/ dosyasına yazar,
/// <c>bank-plan</c> referans hareketten planı kurup alan alan karşılaştırır (WOLVOX'a yazmaz).
/// </summary>
static class BankCommands
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static async Task<int> RunAsync(string[] args, WolvoxReadOnlyDb db) => args[0] switch
    {
        "bank-capture-defaults" => await CaptureDefaults(args, db),
        "bank-plan" => await PlanCompare(args, db),
        _ => 2,
    };

    private static string ProfilePath() => Path.Combine(CliRoot.Dir, "config", "wolvox-bank-zeros.json");

    private static string? Opt(string[] a, string n) { var i = Array.IndexOf(a, n); return i >= 0 && i + 1 < a.Length ? a[i + 1] : null; }

    /// <summary>Referans CARIHR (+ BANKAHR) kayıtlarında açıkça 0 / '' yazılan kolonların profili.</summary>
    private static async Task<int> CaptureDefaults(string[] args, WolvoxReadOnlyDb db)
    {
        var ids = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).Select(long.Parse).ToList();
        if (ids.Count == 0) { Console.Error.WriteLine("bank-capture-defaults <CARIHR.BLKODU...>"); return 2; }
        var reader = new BankGoldenReader(db);
        var refs = new List<GoldenInvoiceReader.GoldenInvoice>();
        foreach (var id in ids) refs.Add(await reader.ReadAsync(id));
        var profile = DefaultValueProfile.Capture(refs);
        profile.Save(ProfilePath());
        foreach (var (t, cols) in profile.Tables) Console.WriteLine($"{t}: {cols.Count} kolon ({string.Join(", ", cols.Keys)})");
        Console.WriteLine($"Yazıldı: {ProfilePath()}");
        return 0;
    }

    /// <summary>Referans hareketten (ISLEM_TURU 4 = banka, 2 = yalnız cari) girdiyi kurar, planı üretir, alan alan karşılaştırır. <c>--profile-from a,b</c> geçici profil.</summary>
    private static async Task<int> PlanCompare(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("bank-plan <CARIHR.BLKODU> [--profile-from a,b]"); return 2; }
        var gr = new BankGoldenReader(db);
        var golden = await gr.ReadAsync(id);
        var h = golden.Tables["CARIHR"][0];
        string? S(object? o) => (o as string)?.Trim();
        decimal D(object? o) => o is null ? 0m : Convert.ToDecimal(o, Inv);
        var turu = Convert.ToInt32(h.GetValueOrDefault("ISLEM_TURU") ?? 0, Inv);
        if (turu is not (4 or 2)) { Console.Error.WriteLine($"CARIHR {id}: ISLEM_TURU {turu} banka (4) ya da yalnız cari (2) hareketi değil."); return 2; }
        var mode = turu == 4 ? BankPostMode.Bank : BankPostMode.Cari;
        var incoming = D(h.GetValueOrDefault("KPB_ATUT")) != 0;
        var amount = D(h.GetValueOrDefault(incoming ? "KPB_ATUT" : "KPB_BTUT"));
        var ids = await new CollectionWriteService(db).ReadCounterIdsAsync();
        var counter = await new WolvoxWriteContextReader(db).ReadCounterAsync(ids.Single());
        long? accountId = h.GetValueOrDefault("BLBNHSKODU") is { } a && Convert.ToInt64(a, Inv) != 0 ? Convert.ToInt64(a, Inv) : null;
        var label = S(h.GetValueOrDefault("BANKA_ADI"));
        var input = new BankInput(mode, incoming, Convert.ToInt64(h["BLCRKODU"], Inv), (DateTime)h["TARIHI"]!, (DateTime)h["KAYIT_TARIHI"]!,
            S(h.GetValueOrDefault("KAYDEDEN")) ?? "SYSDBA", S(h.GetValueOrDefault("ACIKLAMA")), amount, counter, accountId, label,
            string.IsNullOrWhiteSpace(S(h.GetValueOrDefault("DOVIZ_BIRIMI"))) ? null : S(h["DOVIZ_BIRIMI"]));
        var plan = BankPlanBuilder.Build(input);

        // Bu bankada hesap etiketi, planın üreteceği etiketle de karşılaştırılır (BANKA_ADI - TANIMI - TL)
        if (mode == BankPostMode.Bank && accountId is { } acc && await new BankWriteService(db).FindAccountAsync(acc) is { } found)
            Console.WriteLine($"  Hesap etiketi: WOLVOX '{label}' · bizim '{found.Label}' → {(label == found.Label ? "AYNI" : "FARKLI")}");

        var from = Opt(args, "--profile-from");
        var profile = from is null ? DefaultValueProfile.Load(ProfilePath())
            : DefaultValueProfile.Capture(await Task.WhenAll(from.Split(',').Select(x => gr.ReadAsync(long.Parse(x, Inv)))));
        profile.Apply(plan);

        var results = BankGoldenReader.Compare(plan, golden, counter);
        Console.WriteLine($"CARIHR {id} ({(mode == BankPostMode.Bank ? "banka" : "yalnız cari")} {(incoming ? "tahsilat" : "tediye")}): {S(h["EVRAK_NO"])}");
        foreach (var grp in results.GroupBy(r => r.Table))
            Console.WriteLine($"  {grp.Key}: eşleşen {grp.Count(r => r.Verdict == ColumnVerdict.Match)} · farklı {grp.Count(r => r.Verdict == ColumnVerdict.Mismatch)}"
                              + $" · planda eksik {grp.Count(r => r.Verdict == ColumnVerdict.MissingInPlan)} · planda fazla {grp.Count(r => r.Verdict == ColumnVerdict.ExtraInPlan)}"
                              + $" · tetikleyici {grp.Count(r => r.Verdict == ColumnVerdict.TriggerSet)}");
        var problems = results.Where(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan).ToList();
        foreach (var r in problems) Console.WriteLine($"  FARK {r.Verdict} {r.Table}.{r.Column} (plan {r.Plan ?? "∅"} / WOLVOX {r.Golden ?? "∅"})");
        if (problems.Count == 0) Console.WriteLine("  Fark yok: plan referans kayıtla birebir.");
        return problems.Count == 0 ? 0 : 3;
    }
}
