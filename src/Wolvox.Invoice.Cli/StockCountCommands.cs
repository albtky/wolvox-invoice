using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using static Wolvox.Invoice.Adapters.Wolvox.StockCount.StockCountVerifier;

/// <summary>
/// Stok sayımı salt okunur komutları (docs/stock-count-module.md). WOLVOX'a hiçbir şey yazmaz:
/// stock-find, stock-balance, stock-cost-verify.
/// </summary>
static class StockCountCommands
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static string N(decimal? v, string f = "0.####") => v is null ? "∅" : v.Value.ToString(f, Inv);

    public static async Task<int> RunAsync(string[] args, WolvoxReadOnlyDb db)
    {
        var reader = new StockCountReader(db);
        return args[0] switch
        {
            "stock-find" => await Find(args, reader),
            "stock-balance" => await Balance(args, reader),
            "stock-cost-verify" => await CostVerify(args, reader),
            "stock-movements" => await Movements(args, reader),
            "stock-count-show" => await Show(args, db),
            "stock-count-schema" => await Schema(db),
            "stock-count-plan" => await PlanCompare(args, db),
            "stock-count-reverse-plan" => await ReversePlan(args, reader, db),
            "stock-count-capture-defaults" => await CaptureDefaults(args, db),
            _ => 2,
        };
    }

    private static async Task<int> Find(string[] args, StockCountReader reader)
    {
        if (args.Length < 2) { Console.Error.WriteLine("stock-find <stok kodu | barkod>"); return 2; }
        var found = await reader.FindStockAsync(args[1]);
        foreach (var s in found) Console.WriteLine($"{s.Id}\t{s.Code}\t{s.Barcode}\t{s.Name}");
        if (found.Count == 0) Console.WriteLine("Bulunamadı (stok kodu / ana barkod / ek barkod kesin eşleşme).");
        return found.Count == 0 ? 1 : 0;
    }

    private static async Task<int> Balance(string[] args, StockCountReader reader)
    {
        if (args.Length < 2) { Console.Error.WriteLine("stock-balance <stok kodu | barkod | BLKODU> [--at yyyy-MM-dd]"); return 2; }
        var card = (await reader.FindStockAsync(args[1])).FirstOrDefault();
        if (card is null && long.TryParse(args[1], out var id)) card = await reader.GetStockAsync(id);
        if (card is null) { Console.Error.WriteLine("Stok bulunamadı."); return 1; }
        var asOf = GetOption(args, "--at") is { } at ? DateTime.Parse(at, Inv).Date.AddDays(1).AddTicks(-1) : DateTime.Now;
        var depots = await reader.ReadDepotsAsync();
        var ms = await reader.ReadMovementsAsync([card.Id]);

        Console.WriteLine($"{card.Code} · {card.Name} · barkod {card.Barcode ?? "∅"} (BLKODU {card.Id}) · {asOf:yyyy-MM-dd HH:mm} itibarıyla");
        Console.WriteLine($"Ana depo (AYAR.DEPO_ADI): {depots.Main ?? "∅"}  ·  Depolar: {string.Join(", ", depots.Names)}");
        foreach (var (depo, bal) in StockCalculator.BalancesByDepo(ms, asOf))
            Console.WriteLine($"  Bakiye {(depo.Length == 0 ? "(depo adı boş)" : depo),-18} {N(bal)}");
        Console.WriteLine($"  Bakiye tüm depolar      {N(StockCalculator.Balance(ms, asOf, DepoScope.All))}");

        var cost = StockCalculator.WeightedAverage(ms, asOf);
        Console.WriteLine(cost.UnitCost is null
            ? $"  Tip 7 maliyet: hesaplanamadı ({cost.Note})"
            : $"  Tip 7 maliyet (ağırlıklı ortalama, TL): {N(cost.UnitCost, "0.0000")}  (Σ tutar {N(cost.Amount)} / Σ miktar {N(cost.Qty)}, {cost.Movements} giriş){(cost.Note is null ? "" : "  UYARI: " + cost.Note)}");
        return 0;
    }

    /// <summary>Bir sayım fişinin dolu alanları (başlık, ilk satırlar, bağlı stok hareketleri): yazma planının referansı. Salt okunur.</summary>
    private static async Task<int> Show(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("stock-count-show <STOK_SAYIM_SONUC.BLKODU> [--rows <n>]"); return 2; }
        var rows = GetOption(args, "--rows") is { } n ? int.Parse(n, Inv) : 3;
        var g = await new StockCountGoldenReader(db).ReadAsync(id);
        foreach (var (table, list) in g.Tables)
        {
            Console.WriteLine($"-- {table}: {list.Count} satır");
            for (var i = 0; i < Math.Min(rows, list.Count); i++)
            {
                Console.WriteLine($"   #{i + 1}");
                foreach (var (col, val) in list[i])
                {
                    var s = val switch
                    {
                        null => null,
                        string str => str.TrimEnd(),
                        byte[] b => $"<{b.Length} byte>",
                        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffff", Inv),
                        IFormattable f => f.ToString(null, Inv),
                        _ => val.ToString(),
                    };
                    if (string.IsNullOrEmpty(s) || s == "0") continue;
                    Console.WriteLine($"     {col} = {s}");
                }
            }
        }
        return 0;
    }

    private static string ProfilePath() => Path.Combine(CliRoot.Dir, "config", "wolvox-stockcount-zeros.json");

    /// <summary>WOLVOX'un sayım fişlerinde açıkça 0 / '' yazdığı kolonların profili (NULL ↔ 0 farkı olmasın). Yalnızca config/ dosyasına yazar.</summary>
    private static async Task<int> CaptureDefaults(string[] args, WolvoxReadOnlyDb db)
    {
        var ids = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).Select(long.Parse).ToList();
        if (ids.Count == 0) { Console.Error.WriteLine("stock-count-capture-defaults <fiş BLKODU...>"); return 2; }
        var refs = new List<Wolvox.Invoice.Adapters.Wolvox.Write.GoldenInvoiceReader.GoldenInvoice>();
        foreach (var id in ids) refs.Add(await new StockCountGoldenReader(db).ReadAsync(id));
        var profile = Wolvox.Invoice.Adapters.Wolvox.Write.DefaultValueProfile.Capture(refs);
        profile.Save(ProfilePath());
        foreach (var (t, cols) in profile.Tables) Console.WriteLine($"{t}: {cols.Count} kolon ({string.Join(", ", cols.Keys.Take(40))})");
        Console.WriteLine($"Yazıldı: {ProfilePath()}");
        return 0;
    }

    /// <summary>
    /// Referans sayım fişinden girdiyi kurar, planı üretir ve fişle alan alan karşılaştırır (yazmaz). Ön koşul: capture-defaults profili
    /// (kendi fişinden değil, diğer fişlerden yakalanmalı: <c>--profile-from 31,32,34</c> ile geçici profil).
    /// </summary>
    private static async Task<int> PlanCompare(string[] args, WolvoxReadOnlyDb db)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("stock-count-plan <fiş BLKODU> [--profile-from 31,32,34] [--show <n>]"); return 2; }
        var reader = new StockCountReader(db);
        var golden = await new StockCountGoldenReader(db).ReadAsync(id);
        var h = golden.Tables[StockCountGoldenReader.HeaderTable][0];
        string? S(object? o) => (o as string)?.Trim();
        decimal D(object? o) => o is null ? 0m : Convert.ToDecimal(o, Inv);
        var dt = golden.Tables[StockCountGoldenReader.LineTable];
        var infos = await reader.ReadStockInfoAsync(dt.Select(r => Convert.ToInt64(r["BLSTKODU"], Inv)));
        var shIds = await reader.ReadShCounterIdsAsync();
        var counter = await new Wolvox.Invoice.Adapters.Wolvox.Write.WolvoxWriteContextReader(db).ReadCounterAsync(shIds.Single());
        var lines = dt.Select(r =>
        {
            var sid = Convert.ToInt64(r["BLSTKODU"], Inv);
            return new StockCountWriteLine(sid, sid.ToString(Inv), infos.GetValueOrDefault(sid)?.Unit, D(r.GetValueOrDefault("MIKTARI_SAYIM")), D(r.GetValueOrDefault("MIKTARI_ENV")),
                r.GetValueOrDefault("BIRIM_FIYATI") is { } p && D(p) != 0 ? D(p) : null, infos.GetValueOrDefault(sid)?.MainStockCode);
        }).ToList();
        var zeroDiff = lines.Count(l => l.Diff == 0);
        var input = new StockCountWriteInput(S(h["DEPO_ADI"])!, (DateTime)h["ISLEM_TARIHI"]!, (DateTime)h["KAYIT_TARIHI"]!, S(h["KAYDEDEN"]) ?? "SYSDBA", counter, lines,
            Convert.ToInt32(h["MALIYET_TIPI"], Inv), S(h["HESAP"]) ?? "TL");
        var plan = StockCountPlanBuilder.Build(input);

        var from = GetOption(args, "--profile-from");
        var profile = from is null ? Wolvox.Invoice.Adapters.Wolvox.Write.DefaultValueProfile.Load(ProfilePath())
            : Wolvox.Invoice.Adapters.Wolvox.Write.DefaultValueProfile.Capture(
                await Task.WhenAll(from.Split(',').Select(x => new StockCountGoldenReader(db).ReadAsync(long.Parse(x, Inv)))));
        profile.Apply(plan);

        var results = StockCountWriteService.CompareToGolden(plan, golden, counter);
        Console.WriteLine($"Fiş {id}: depo {input.Depo}, tip {input.CostType}, {input.Account}; WOLVOX satır {dt.Count} (fark 0 olan: {zeroDiff}), plan satırı {lines.Count(l => l.Diff != 0)}");
        foreach (var grp in results.GroupBy(r => r.Table))
            Console.WriteLine($"  {grp.Key}: eşleşen {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.Match)} · farklı {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.Mismatch)}"
                              + $" · planda eksik {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.MissingInPlan)} · planda fazla {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.ExtraInPlan)}"
                              + $" · tetikleyici {grp.Count(r => r.Verdict == Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.TriggerSet)}");
        var problems = results.Where(r => r.Verdict is Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.Mismatch or Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.MissingInPlan or Wolvox.Invoice.Adapters.Wolvox.Write.ColumnVerdict.ExtraInPlan).ToList();
        var show = GetOption(args, "--show") is { } s ? int.Parse(s, Inv) : 25;
        foreach (var grp in problems.GroupBy(r => (r.Table, r.Column, r.Verdict)).OrderByDescending(g => g.Count()).Take(show))
        {
            var first = grp.First();
            Console.WriteLine($"  FARK {grp.Key.Verdict} {grp.Key.Table}.{grp.Key.Column} ×{grp.Count()} (örnek satır {first.RowIndex}: plan {first.Plan ?? "∅"} / WOLVOX {first.Golden ?? "∅"})");
        }
        if (problems.Count == 0) Console.WriteLine("  Fark yok: plan referans fişle birebir.");
        return problems.Count == 0 ? 0 : 3;
    }

    /// <summary>Bir WOLVOX sayım fişini tersine çevirmek için hedef adetleri hesaplar (yazmaz): "Tersine sayım" düğmesinin salt okunur kanıtı.</summary>
    private static async Task<int> ReversePlan(string[] args, StockCountReader reader, WolvoxReadOnlyDb db)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("stock-count-reverse-plan <fiş BLKODU>"); return 2; }
        var header = (await reader.ReadCountHeadersAsync(id, 1)).Single();
        var lines = (await reader.ReadCountLinesAsync(id)).Where(l => l.Diff is { } d && d != 0).ToList();
        var ids = lines.Select(l => l.StockId).ToList();
        var infos = await reader.ReadStockInfoAsync(ids);
        var movements = await reader.ReadMovementsAsync(ids);
        var scope = DepoScope.Only(header.Depo ?? "");
        var now = DateTime.Now;
        var system = ids.Distinct().ToDictionary(i => i, i => StockCalculator.Balance(movements.Where(m => m.StockId == i), now, scope));
        var r = StockCountReversalPlanner.Plan(lines.Select(l => new ReversalSource(l.StockId, infos.GetValueOrDefault(l.StockId)?.Code ?? l.StockId.ToString(Inv), l.Diff!.Value)), system);
        Console.WriteLine($"Fiş {id} · depo {header.Depo} · {lines.Count} fark satırı · geri alma: {(r.Errors.Count == 0 ? "MÜMKÜN" : "MÜMKÜN DEĞİL")}");
        foreach (var l in lines.Take(10))
            Console.WriteLine($"  {infos.GetValueOrDefault(l.StockId)?.Code,-16} fiş farkı {N(l.Diff)} · şimdi {N(system[l.StockId])} · hedef {N(system[l.StockId] - l.Diff)}");
        foreach (var e in r.Errors.Take(5)) Console.WriteLine("  HATA " + e);
        if (r.Errors.Count > 5) Console.WriteLine($"  … {r.Errors.Count - 5} hata daha");
        return r.Errors.Count == 0 ? 0 : 3;
    }

    private static async Task<int> Schema(WolvoxReadOnlyDb db)
    {
        var (gens, triggers) = await new StockCountGoldenReader(db).ReadSchemaInfoAsync();
        Console.WriteLine("Generator'lar: " + string.Join(", ", gens));
        foreach (var t in triggers)
        {
            Console.WriteLine($"-- {t.Table}.{t.Name} tip {t.Type}{(t.Inactive ? " (PASİF)" : "")}");
            if (!t.Name.StartsWith("WEBENTTRG_", StringComparison.Ordinal)) Console.WriteLine(t.Source);   // WEBENT günlük tetikleyicisi her tabloda aynı
        }
        return 0;
    }

    private static async Task<int> Movements(string[] args, StockCountReader reader)
    {
        if (args.Length < 2 || !long.TryParse(args[1], out var id)) { Console.Error.WriteLine("stock-movements <stok BLKODU> [--until yyyy-MM-dd HH:mm]"); return 2; }
        var until = GetOption(args, "--until") is { } u ? DateTime.Parse(u, Inv) : DateTime.MaxValue;
        var ms = (await reader.ReadMovementsAsync([id])).Where(m => m.Date <= until).OrderBy(m => m.Date).ThenBy(m => m.Id);
        Console.WriteLine("BLKODU\ttarih\ttür\tdepo\tmiktar\tKPB_TUTARI\tgiriş\tçıkış\tDOVIZ_TUTARI\tsayım\tMALIYETE_EKLE\tDEVIR\tIADE");
        foreach (var m in ms)
            Console.WriteLine($"{m.Id}\t{m.Date:yyyy-MM-dd HH:mm}\t{m.Type}\t{m.Depo ?? "∅"}\t{N(m.Qty)}\t{N(m.Amount)}\t{N(m.In)}\t{N(m.Out)}\t{N(m.FxAmount)}\t{m.CountId?.ToString() ?? ""}\t{m.AddToCost?.ToString() ?? "∅"}\t{m.Carryover?.ToString() ?? "∅"}\t{m.Return?.ToString() ?? "∅"}");
        return 0;
    }

    private static async Task<int> CostVerify(string[] args, StockCountReader reader)
    {
        long? only = GetOption(args, "--fis") is { } f ? long.Parse(f, Inv) : null;
        var last = GetOption(args, "--last") is { } l ? int.Parse(l, Inv) : 5;
        var maxDetails = GetOption(args, "--details") is { } d ? int.Parse(d, Inv) : 8;
        var depots = await reader.ReadDepotsAsync();
        var headers = (await reader.ReadCountHeadersAsync(only, last)).OrderBy(h => h.Id).ToList();
        Console.WriteLine($"Ana depo: {depots.Main ?? "∅"} · {headers.Count} fiş denetleniyor (yalnızca okuma)");
        var bad = 0;
        foreach (var h in headers)
        {
            var lines = await reader.ReadCountLinesAsync(h.Id);
            var ms = await reader.ReadMovementsAsync(lines.Select(x => x.StockId));
            var res = StockCountVerifier.Verify(h, lines, ms, depots.Main);
            Console.WriteLine();
            Console.WriteLine($"Fiş {h.Id} · {h.Date:yyyy-MM-dd HH:mm} · depo {h.Depo ?? "∅"} · tip {h.CostType} · hesap {h.Account} · {lines.Count} satır · toplam {N(h.Total)}");
            Console.WriteLine($"  Fiyat: eşleşen {res.Count(PriceVerdict.Match)} · ikisi de boş {res.Count(PriceVerdict.BothEmpty)} · WOLVOX boş/biz dolu {res.Count(PriceVerdict.WolvoxEmpty)}"
                              + $" · biz boş/WOLVOX dolu {res.Count(PriceVerdict.OursEmpty)} · FARKLI {res.Count(PriceVerdict.Mismatch)} · denetlenmedi {res.Count(PriceVerdict.NotChecked)}");
            Console.WriteLine($"  Döviz tutarıyla eşleşen {res.Lines.Count(x => x.FxMatches)} · Tutar=fark×fiyat {res.Lines.Count(x => x.TotalOk)}/{lines.Count} · Fark=sayılan−ENV {res.Lines.Count(x => x.DiffOk)}/{lines.Count}");
            foreach (var scope in res.Lines.FirstOrDefault()?.BalanceMatches.Keys ?? [])
                Console.WriteLine($"  Sistem bakiyesi (ENV) eşleşen [{scope}]: {res.BalanceOk(scope)}/{lines.Count}");
            bad += res.Count(PriceVerdict.Mismatch) + res.Count(PriceVerdict.OursEmpty);

            if (args.Contains("--variants") && h.CostType == 7)
                foreach (var v in StockCountVerifier.ScoreVariants(h, lines, ms))
                    Console.WriteLine($"  Varyant [{v.Label}]: eşleşen {v.Match} · farklı {v.Mismatch} · WOLVOX boş & bizim boş {v.EmptyOk} · WOLVOX boş ama biz dolu {v.EmptyWrong}");

            var firstScope = res.Lines.FirstOrDefault()?.BalanceMatches.Keys.FirstOrDefault();
            if (firstScope is not null)
                foreach (var x in res.Lines.Where(x => !x.BalanceMatches[firstScope]).Take(GetOption(args, "--bal") is { } bn ? int.Parse(bn, Inv) : 0))
                    Console.WriteLine($"    Bakiye farkı stok {x.Line.StockId}: WOLVOX ENV {N(x.Line.Env)} · bizim [{firstScope}] {N(x.BalanceStrict)}");

            foreach (var x in res.Lines.Where(x => x.Price is PriceVerdict.Mismatch or PriceVerdict.OursEmpty or PriceVerdict.WolvoxEmpty).Take(maxDetails))
                Console.WriteLine($"    {x.Price} stok {x.Line.StockId}: WOLVOX {N(x.Line.UnitPrice, "0.0000")} · bizim {N(x.Cost.UnitCost, "0.0000")}"
                                  + $" (Σ {N(x.Cost.Amount)}/{N(x.Cost.Qty)}, {x.Cost.Movements} giriş) · dövizle {N(x.CostFx.UnitCost, "0.0000")}{(x.Cost.Note is null ? "" : " · " + x.Cost.Note)}");
        }
        Console.WriteLine();
        Console.WriteLine(bad == 0 ? "Fiyat farkı yok." : $"Fiyat farkı/eksiği: {bad} satır.");
        return bad == 0 ? 0 : 3;
    }

    private static string? GetOption(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }
}
