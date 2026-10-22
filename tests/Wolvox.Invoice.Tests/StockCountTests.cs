using Wolvox.Invoice.Adapters.Wolvox.StockCount;

namespace Wolvox.Invoice.Tests;

/// <summary>
/// Stok sayımı hesapları (Tip 7 ağırlıklı ortalama maliyet, depo bakiyesi). Hareketler 001'den (salt okunur keşif,
/// docs/stock-count-module.md §8) alınan gerçek STOKHR satırlarının yalnızca ilgili alanlarıdır; beklenen değerler
/// WOLVOX'un kendi sayım fişine yazdığı BIRIM_FIYATI / MIKTARI_ENV'dir.
/// </summary>
public class StockCountTests
{
    private const string Main = "PRODOSMAGAZA";
    private static long nextId = 1;

    // MALIYETE_EKLE: sayım hareketlerinde 0, diğerlerinde 1 (001 gözlemi)
    private static StockMovement In(long stock, string date, decimal qty, decimal amount, string? depo = Main, long? count = null, int? carryover = 0) =>
        new(nextId++, stock, 1, DateTime.Parse(date), depo, qty, amount, qty, 0m, null, count, count is null ? 1 : 0, carryover);

    private static StockMovement Out(long stock, string date, decimal qty, string? depo = Main, long? count = null) =>
        new(nextId++, stock, 0, DateTime.Parse(date), depo, qty, 0m, 0m, qty, null, count, count is null ? 1 : 0, 0);

    // Stok 7575 (TURBOX GT 740): fiş 32 ve 33'te WOLVOX BIRIM_FIYATI = 519,9500375, MIKTARI_ENV = 3 ve −1
    private static List<StockMovement> Stock7575() =>
    [
        In(7575, "2023-07-31 09:38", 5m, 0m),                       // AF00162, tutarı boş
        In(7575, "2023-10-30 16:55", 7m, 0m),                       // SH02432
        Out(7575, "2023-11-25 13:12", 3m), Out(7575, "2023-11-27 18:35", 1m), Out(7575, "2023-12-06 17:55", 3m),
        Out(7575, "2023-12-12 18:16", 1m), Out(7575, "2023-12-13 15:35", 1m), Out(7575, "2024-08-30 15:38", 3m),
        In(7575, "2024-09-21 11:56", 3m, 6020.5134m),               // AF00929
        Out(7575, "2024-09-21 12:48", 1m),
        In(7575, "2025-05-28 09:37", 1m, 2298.6872m),               // AF01221
        Out(7575, "2026-03-27 15:33", 3m, count: 32),               // fiş 32 (sayım çıkışı)
        Out(7575, "2026-04-03 12:52", 1m),
        In(7575, "2026-04-06 17:27", 1m, 0m, count: 33),            // fiş 33 (sayım girişi)
    ];

    private static CostResult Tip7(IEnumerable<StockMovement> ms, string at, long? own, bool fx = false) =>
        StockCalculator.WeightedAverage(ms, DateTime.Parse(at), own, StockCalculator.Tip7Rule(fx));

    [Fact]
    public void Tip7_AgirlikliOrtalama_Stok7575_WolvoxFiyatiylaAyni()
    {
        var ms = Stock7575();
        foreach (var (count, date) in new[] { (32L, "2026-03-27 15:33"), (33L, "2026-04-06 17:27") })
        {
            var r = Tip7(ms, date, count);
            Assert.Equal(519.9500375m, r.UnitCost);
            Assert.Equal((16m, 8319.2006m, 4), (r.Qty, r.Amount, r.Movements));
        }
    }

    [Fact]
    public void Bakiye_Stok7575_FisTarihindeMiktarEnvIleAyni()
    {
        var ms = Stock7575();
        Assert.Equal(3m, StockCalculator.Balance(ms, DateTime.Parse("2026-03-27 15:33"), DepoScope.Only(Main), excludeCount: 32));
        Assert.Equal(-1m, StockCalculator.Balance(ms, DateTime.Parse("2026-04-06 17:27"), DepoScope.Only(Main), excludeCount: 33));
    }

    // Stok 16 (adaptör): eksi miktarlı girişler dahil; fiş 33'te WOLVOX = 179,7364166666670, MIKTARI_ENV = −1
    private static List<StockMovement> Stock16() =>
    [
        In(16, "2022-01-01", -6m, -960m, depo: null, carryover: 1), In(16, "2022-01-01", 1m, 47.721m, depo: null, carryover: 1),
        In(16, "2022-01-01", -6m, 0m, carryover: 1), In(16, "2022-01-01", 1m, 0m, carryover: 1),   // depo kopyaları (DEVIR=1)
        In(16, "2022-12-10 16:38", 5m, 0m, count: 5),               // fiş 5 sayım girişi
        Out(16, "2023-12-18 12:16", 1m),
        In(16, "2023-12-19 12:17", 1m, 193.333333333333m),
        Out(16, "2026-03-30 11:57", 1m),
        In(16, "2026-04-06 17:27", 1m, 0m, count: 33),
    ];

    [Fact]
    public void Tip7_EksiMiktarliGirisler_Stok16()
    {
        var r = Tip7(Stock16(), "2026-04-06 17:27", 33);
        Assert.Equal(-4m, r.Qty);
        Assert.Equal(179.7364167m,Math.Round(r.UnitCost!.Value, 7));
    }

    [Fact]
    public void Tip7_Fis5_DevirDepoKopyalariVeSayimGirisiOrtalamayaGirmez()
    {
        // 2022 fişi: WOLVOX BIRIM_FIYATI 182,4558 = −912,279 / −5; depo adlı DEVIR kopyaları ve sayım girişi (MALIYETE_EKLE=0) hariç
        foreach (long? own in new long?[] { null, 5 })
            Assert.Equal(182.4558m, Math.Round(Tip7(Stock16(), "2022-12-10 16:38", own).UnitCost!.Value, 4));
    }

    [Fact]
    public void Tip7_HareketYoksaYadaMiktarSifirsaFiyatYok()
    {
        Assert.Null(StockCalculator.WeightedAverage([], DateTime.Now).UnitCost);
        var zero = new[] { In(1, "2026-01-01", 2m, 10m), In(1, "2026-01-02", -2m, -4m) };
        var r = StockCalculator.WeightedAverage(zero, DateTime.Now);
        Assert.Null(r.UnitCost);
        Assert.Equal("Giriş miktarı toplamı 0", r.Note);
    }

    [Fact]
    public void Tip7_CikisHareketleriVeIleriTarihliGirisSayilmaz()
    {
        var ms = new[] { In(1, "2026-01-01", 10m, 100m), Out(1, "2026-01-02", 4m), In(1, "2026-03-01", 10m, 1000m) };
        Assert.Equal(10m, StockCalculator.WeightedAverage(ms, DateTime.Parse("2026-02-01")).UnitCost);
    }

    [Fact]
    public void DepoKapsami_BosDepoKurallari()
    {
        var ms = new[]
        {
            In(1, "2026-01-01", 10m, 0m, depo: Main), In(1, "2026-01-01", 5m, 0m, depo: null),
            In(1, "2026-01-01", 7m, 0m, depo: "BELSA"), Out(1, "2026-01-02", 2m, depo: "belsa"),
        };
        var asOf = DateTime.Parse("2026-02-01");
        Assert.Equal(10m, StockCalculator.Balance(ms, asOf, DepoScope.Only(Main)));
        Assert.Equal(15m, StockCalculator.Balance(ms, asOf, DepoScope.WithNullAs(Main)));
        Assert.Equal(5m, StockCalculator.Balance(ms, asOf, DepoScope.Only("BELSA")));      // büyük/küçük harf duyarsız
        Assert.Equal(20m, StockCalculator.Balance(ms, asOf, DepoScope.All));
        var by = StockCalculator.BalancesByDepo(ms, asOf);
        Assert.Equal((10m, 5m, 5m), (by[Main], by[""], by["BELSA"]));
    }

    [Fact]
    public void Dogrulayici_Stok7575Fis33_FiyatVeBakiyeEslesir()
    {
        var header = new StockCountReader.CountHeader(33, Main, DateTime.Parse("2026-04-06 17:27"), 7, "TL", null, "Sayım Düzenleme");
        var line = new StockCountReader.CountLine(6422, 33, 7575, -1m, null, 1m, 519.9500375m, 519.95m);
        var res = StockCountVerifier.Verify(header, [line], Stock7575(), Main);
        var l = Assert.Single(res.Lines);
        Assert.Equal(StockCountVerifier.PriceVerdict.Match, l.Price);
        Assert.True(l.TotalOk && l.DiffOk);
        Assert.Equal(1, res.BalanceOk($"yalnız {Main}"));
    }

    [Fact]
    public void Dogrulayici_Tip7DisindaDenetlenmez_FarkliFiyatYakalanir()
    {
        var ms = Stock7575();
        var h1 = new StockCountReader.CountHeader(35, Main, DateTime.Parse("2026-04-06 17:27"), 1, "$", null, null);
        var h7 = h1 with { CostType = 7, Account = "TL" };
        var line = new StockCountReader.CountLine(1, 35, 7575, -1m, null, 1m, 32m, 32m);
        Assert.Equal(StockCountVerifier.PriceVerdict.NotChecked, StockCountVerifier.Verify(h1, [line], ms, Main).Lines[0].Price);
        Assert.Equal(StockCountVerifier.PriceVerdict.Mismatch, StockCountVerifier.Verify(h7, [line], ms, Main).Lines[0].Price);
    }
}
