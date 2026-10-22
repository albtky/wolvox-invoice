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
