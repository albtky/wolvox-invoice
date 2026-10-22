using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Tests;

/// <summary>Sayım oturumu deposu (bellek içi SQLite) ve önizleme hesabı. WOLVOX'a dokunmaz.</summary>
public class StockCountSessionTests
{
    private static StockCountSession NewSession(SubmissionStore store, string depo = "CARSIYAPI")
    {
        var now = DateTimeOffset.Now;
        var s = new StockCountSession(Guid.NewGuid().ToString("N"), "Deneme", depo, StockCountStatus.Open, "tester", now, now);
        store.InsertStockCountSession(s);
        return s;
    }

    [Fact]
    public void Okutma_AdetEklenir_OkutmaSayisiArtar_DecimalKorunur()
    {
        using var store = SubmissionStore.OpenInMemory();
        var s = NewSession(store);
        Assert.Equal((1m, 1), store.UpsertStockCountItem(s.Id, 7575, "ST02626", "EKRAN KARTI", "8690000000017", 1m, add: true, "u"));
        Assert.Equal((3.5m, 2), store.UpsertStockCountItem(s.Id, 7575, "ST02626", "EKRAN KARTI", "8690000000017", 2.5m, add: true, "u"));
        var item = Assert.Single(store.ListStockCountItems(s.Id));
        Assert.Equal((3.5m, 2, "ST02626"), (item.Counted, item.Scans, item.StockCode));
        var listed = Assert.Single(store.ListStockCountSessions());
        Assert.Equal((1, 3.5m), (listed.ItemCount, listed.TotalCounted));
    }

    [Fact]
    public void AdetAyarla_DogrudanDegisir_OkutmaSayisiAyniKalir_SifirGecerli()
    {
        using var store = SubmissionStore.OpenInMemory();
        var s = NewSession(store);
        store.UpsertStockCountItem(s.Id, 1, "A", null, null, 5m, add: true, "u");
        Assert.Equal((0m, 1), store.UpsertStockCountItem(s.Id, 1, "A", null, null, 0m, add: false, "u"));
    }

    [Fact]
    public void KapaliOturumda_OkutmaSilmeIptal_Reddedilir()
    {
        using var store = SubmissionStore.OpenInMemory();
        var s = NewSession(store);
        store.UpsertStockCountItem(s.Id, 1, "A", null, null, 1m, add: true, "u");
        Assert.True(store.CancelStockCountSession(s.Id));
        Assert.False(store.CancelStockCountSession(s.Id));
        Assert.Null(store.UpsertStockCountItem(s.Id, 1, "A", null, null, 1m, add: true, "u"));
        Assert.False(store.RemoveStockCountItem(s.Id, 1));
        Assert.Single(store.ListStockCountItems(s.Id));   // iptal kayıt silmez
        Assert.Equal(StockCountStatus.Cancelled, store.GetStockCountSession(s.Id)!.Status);
    }

    [Fact]
    public void Silme_AcikOturumdaCikarir_OturumlarAyriKalir()
    {
        using var store = SubmissionStore.OpenInMemory();
        var a = NewSession(store); var b = NewSession(store, "BELSA");
        store.UpsertStockCountItem(a.Id, 1, "A", null, null, 1m, add: true, "u");
        store.UpsertStockCountItem(b.Id, 1, "A", null, null, 9m, add: true, "u");
        Assert.True(store.RemoveStockCountItem(a.Id, 1));
        Assert.Empty(store.ListStockCountItems(a.Id));
        Assert.Equal(9m, Assert.Single(store.ListStockCountItems(b.Id)).Counted);
    }

    // ---- önizleme ----
    private const string Depo = "CARSIYAPI";
    private static readonly DateTime Now = new(2026, 10, 23, 12, 0, 0);
    private static long id = 1;

    private static StockMovement In(long stock, decimal qty, decimal amount, string? depo) =>
        new(id++, stock, 1, new DateTime(2026, 1, 1), depo, qty, amount, qty, 0m, null, null, 1, 0);

    private static StockMovement Out(long stock, decimal qty, string? depo) =>
        new(id++, stock, 0, new DateTime(2026, 2, 1), depo, qty, 0m, 0m, qty, null, null, 1, 0);

    [Fact]
    public void Onizleme_FarkMaliyetVeTLKarsiligi_YalnizSayimDeposuSayilir()
    {
        // Stok 1: ana depoda 10 adet (toplam 1000 TL) görünüyor, CARSIYAPI'de hareket yok → ilk sayımda sistem 0
        var ms = new[] { In(1, 10m, 1000m, "PRODOSMAGAZA"), Out(1, 4m, "PRODOSMAGAZA") };
        var p = StockCountPreviewBuilder.Build(Depo, [new CountedStock(1, "ST1", "Ürün", "869", 6m)], ms, Now);
        var l = Assert.Single(p.Lines);
        Assert.Equal((0m, 6m), (l.System, l.Diff));
        Assert.Equal(100m, l.UnitCost);                   // 1000 / 10 (çıkışlar ortalamaya girmez)
        Assert.Equal(600m, l.DiffValue);
        Assert.Equal(CostState.Rule, l.CostState);
        Assert.Equal((6m, 12m), (l.OtherDepos, l.TotalAfter));   // başka depoda 6 vardı → toplam 12
        Assert.Contains(l.Warnings, w => w.StartsWith("ÇİFT SAYIM", StringComparison.Ordinal));
        Assert.Equal(1, p.Totals.DoubleCountRisks);
        Assert.Equal(600m, p.Totals.NetValue);
    }

    [Fact]
    public void Onizleme_EksiFark_VeSifirFarkTotallereGirmez_MaliyetsizSatirAyrilir()
    {
        var ms = new[]
        {
            In(1, 10m, 500m, Depo),     // sistem 10, sayılan 7 → −3 × 50
            In(2, 5m, 0m, Depo),        // maliyeti 0 → fiyat yok
            In(3, 4m, 80m, Depo),       // sayılan 4 → fark 0
        };
        var p = StockCountPreviewBuilder.Build(Depo,
            [new CountedStock(1, "A", null, null, 7m), new CountedStock(2, "B", null, null, 3m), new CountedStock(3, "C", null, null, 4m)], ms, Now);
        Assert.Equal((3, 2, 0, 2), (p.Totals.Lines, p.Totals.LinesWithDiff, p.Totals.Increases, p.Totals.Decreases));
        Assert.Equal(-150m, p.Totals.DecreaseValue);
        Assert.Equal(-150m, p.Totals.NetValue);
        Assert.Equal(1, p.Totals.DiffLinesWithoutCost);
        Assert.Equal(-5m, p.Totals.TotalStockEffect);      // −3 + −2
        var b = p.Lines.Single(x => x.Code == "B");
        Assert.Equal((CostState.None, (decimal?)null), (b.CostState, b.DiffValue));
        Assert.Contains(b.Warnings, w => w.StartsWith("Maliyet doğrulanamadı", StringComparison.Ordinal));
        Assert.Empty(p.Lines.Single(x => x.Code == "C").Warnings);
    }

    [Fact]
    public void Onizleme_BosDepoHareketiSistemBakiyesineGirmez_AmaCiftSayimUyarisindaGorunur()
    {
        var ms = new[] { In(1, 8m, 80m, null) };     // DEPO_ADI boş eski hareket
        var l = Assert.Single(StockCountPreviewBuilder.Build(Depo, [new CountedStock(1, "A", null, null, 2m)], ms, Now).Lines);
        Assert.Equal((0m, 2m, 8m, 10m), (l.System, l.Diff, l.BlankDepo, l.TotalAfter));
        Assert.Contains(l.Warnings, w => w.StartsWith("ÇİFT SAYIM", StringComparison.Ordinal));
    }

    [Fact]
    public void Onizleme_NegatifSistemBakiyesiUyarilir()
    {
        var ms = new[] { In(1, 2m, 20m, Depo), Out(1, 5m, Depo) };
        var l = Assert.Single(StockCountPreviewBuilder.Build(Depo, [new CountedStock(1, "A", null, null, 0m)], ms, Now).Lines);
        Assert.Equal((-3m, 3m), (l.System, l.Diff));
        Assert.Contains(l.Warnings, w => w.StartsWith("Sistem bakiyesi negatif", StringComparison.Ordinal));
    }
}
