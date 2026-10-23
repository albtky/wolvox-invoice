using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Tests;

/// <summary>Sayım yazma planı (saf) ve oturumun POSTING/POSTED geçişleri. WOLVOX'a dokunmaz; plan 001 referans fişleriyle (27, 28, 33) birebir doğrulandı.</summary>
public class StockCountWriteTests
{
    private static readonly InvoiceCounter Sh = new(13, "SH", 5, "SH", null, null);
    private static readonly DateTime At = new(2026, 4, 6, 17, 27, 0);
    private static readonly DateTime Recorded = new(2026, 4, 6, 17, 27, 45, 117);

    private static StockCountWriteInput Input(params StockCountWriteLine[] lines) =>
        new("PRODOSMAGAZA", At, Recorded, "SYSDBA", Sh, lines);

    [Fact]
    public void Plan_EksiFarkCikis_ArtiFarkGiris_TutarVeAlanlar()
    {
        // fiş 33: stok 9668 sistem 14 → sayılan 0 (çıkış 14, fiyat 14816,925283…); stok 16 sistem −1 → 0 (giriş 1, 179,7364…)
        var plan = StockCountPlanBuilder.Build(Input(
            new StockCountWriteLine(9668, "9668", "ADET", 0m, 14m, 14816.9252830189m),
            new StockCountWriteLine(16, "16", "ADET", 0m, -1m, 179.736416666667m, MainStockCode: "ANA-1")));

        var header = Assert.Single(plan.RowsOf("STOK_SAYIM_SONUC"));
        Assert.Equal("Sayım Düzenleme", Lit(header, "ACIKLAMA"));
        Assert.Equal((7, "TL", "PRODOSMAGAZA"), (Lit(header, "MALIYET_TIPI"), Lit(header, "HESAP"), Lit(header, "DEPO_ADI")));
        Assert.Equal(-207436.954m + 179.7364m, (decimal)Lit(header, "TOPLAM_TUTAR")!, 4);   // satır tutarlarının toplamı

        var dt = plan.RowsOf("STOK_SAYIM_SONUC_DT").ToList();
        Assert.Equal(2, dt.Count);
        Assert.Equal(14m, Lit(dt[0], "MIKTARI_ENV")); Assert.Null(Lit(dt[0], "MIKTARI_SAYIM")); Assert.Equal(-14m, Lit(dt[0], "MIKTARI_FARK"));   // sayılan 0 → boş
        Assert.Equal(-207436.954m, (decimal)Lit(dt[0], "TOPLAM_TUTAR")!, 3);
        Assert.Equal(-1m, Lit(dt[1], "MIKTARI_ENV")); Assert.Equal(1m, Lit(dt[1], "MIKTARI_FARK"));

        var hr = plan.RowsOf("STOKHR").ToList();
        Assert.Equal((0, 14m), (Lit(hr[0], "TUTAR_TURU"), Lit(hr[0], "KPB_CMIK")));        // eksi fark: çıkış
        Assert.False(hr[0].Columns.ContainsKey("KPB_GMIK"));
        Assert.Equal((1, 1m), (Lit(hr[1], "TUTAR_TURU"), Lit(hr[1], "KPB_GMIK")));         // artı fark: giriş
        Assert.All(hr, r => Assert.Equal(("Stok Sayımı ve Düzenleme", "Sayım Düzenleme", 1), (Lit(r, "ACIKLAMA"), Lit(r, "OZEL_KODU"), Lit(r, "KPBDVZ"))));
        Assert.Equal("ANA-1", Lit(hr[1], "ANA_STOKKODU"));
        Assert.Null(Lit(hr[0], "ANA_STOKKODU"));   // ana stoğu olmayanda boş (yürütücü NULL kolonları yazmaz)
        // maliyet/fiyat STOKHR'ye yazılmaz (yalnız fişte); *_M alanlarını tetikleyici doldurur
        Assert.DoesNotContain(hr[0].Columns.Keys, k => k is "KPB_FIYATI" or "KPB_TUTARI" or "KPB_CMIK_M" or "KPB_GMIK_M");
    }

    [Fact]
    public void Plan_HerHareketSHSayacindanAyriNumaraAlir_VeFisaBaglanir()
    {
        var plan = StockCountPlanBuilder.Build(Input(
            new StockCountWriteLine(1, "A", "ADET", 3m, 0m, null), new StockCountWriteLine(2, "B", "ADET", 5m, 2m, null)));
        Assert.Equal(new[] { "SAYAC_SH_13_GEN", "SAYAC_SH_13_GEN" }, plan.Generators.Where(g => g.Generator.StartsWith("SAYAC_")).Select(g => g.Generator));
        Assert.Contains(plan.Generators, g => g.Generator == "STOK_SAYIM_SONUC_GEN");
        Assert.Equal(2, plan.Generators.Count(g => g.Generator == "STOK_SAYIM_SONUC_DT_GEN"));
        Assert.Equal(2, plan.Generators.Count(g => g.Generator == "STOKHR_GEN"));
        var ids = new Dictionary<string, long> { ["SAYAC#1"] = 8260, ["SAYAC#2"] = 8261, [StockCountPlanBuilder.HeaderAlias] = 36 };
        var hr = plan.RowsOf("STOKHR").ToList();
        Assert.Equal("SH08260", WolvoxPlanExecutor.Resolve(hr[0].Columns["EVRAK_NO"], ids));
        Assert.Equal("SH08261", WolvoxPlanExecutor.Resolve(hr[1].Columns["EVRAK_NO"], ids));
        Assert.All(hr, r => Assert.Equal(36L, WolvoxPlanExecutor.Resolve(r.Columns["BLSAYIMKODU"], ids)));
        Assert.All(plan.RowsOf("STOK_SAYIM_SONUC_DT"), r => Assert.Equal(36L, WolvoxPlanExecutor.Resolve(r.Columns["BLMASKODU"], ids)));
    }

    [Fact]
    public void Plan_FiyatsizSatirdaFiyatTutarBos_FarkiOlmayanSatirYazilmaz_ToplamYalnizFiyatlilardan()
    {
        var plan = StockCountPlanBuilder.Build(Input(
            new StockCountWriteLine(1, "A", "ADET", 10m, 10m, 50m),     // fark yok
            new StockCountWriteLine(2, "B", "ADET", 4m, 1m, null),      // maliyet yok
            new StockCountWriteLine(3, "C", "ADET", 2m, 0m, 25m)));
        Assert.Equal(2, plan.RowsOf("STOK_SAYIM_SONUC_DT").Count());
        var dt = plan.RowsOf("STOK_SAYIM_SONUC_DT").ToList();
        Assert.Null(Lit(dt[0], "BIRIM_FIYATI")); Assert.Null(Lit(dt[0], "TOPLAM_TUTAR"));
        Assert.Equal(50m, Lit(plan.RowsOf("STOK_SAYIM_SONUC").Single(), "TOPLAM_TUTAR"));
    }

    [Fact]
    public void Plan_FiyatHicYoksaFisToplamiBos_FarkYoksaYaziImkansiz_TLDisiDesteklenmez()
    {
        var noPrice = StockCountPlanBuilder.Build(Input(new StockCountWriteLine(1, "A", "ADET", 1m, 0m, null)));
        Assert.Null(Lit(noPrice.RowsOf("STOK_SAYIM_SONUC").Single(), "TOPLAM_TUTAR"));
        Assert.Throws<InvalidOperationException>(() => StockCountPlanBuilder.Build(Input(new StockCountWriteLine(1, "A", "ADET", 5m, 5m, 1m))));
        Assert.Throws<NotSupportedException>(() => StockCountPlanBuilder.Build(Input(new StockCountWriteLine(1, "A", "ADET", 1m, 0m, 1m)) with { Account = "$" }));
    }

    [Fact]
    public void Ozet_SistemVeSayilanDegisirseDegisir_SiraBagimsiz()
    {
        var a = new StockCountWriteLine(1, "A", null, 5m, 2m, null); var b = new StockCountWriteLine(2, "B", null, 1m, 0m, null);
        var h = StockCountWriteService.HashOf("belsa", [a, b]);
        Assert.Equal(h, StockCountWriteService.HashOf("BELSA", [b, a]));
        Assert.NotEqual(h, StockCountWriteService.HashOf("BELSA", [a with { System = 3m }, b]));
        Assert.NotEqual(h, StockCountWriteService.HashOf("BELSA", [a with { Counted = 6m }, b]));
    }

    [Fact]
    public void Oturum_YazimBirKezBaslar_HataYaGeriAlinirYaIslenir_KilitliOturumDegismez()
    {
        using var store = SubmissionStore.OpenInMemory();
        var now = DateTimeOffset.Now;
        var s = new StockCountSession("s1", "T", "BELSA", StockCountStatus.Open, "u", now, now);
        store.InsertStockCountSession(s);
        store.UpsertStockCountItem("s1", 1, "A", null, null, 2m, add: true, "u");

        Assert.True(store.TryBeginStockCountPost("s1"));
        Assert.False(store.TryBeginStockCountPost("s1"));                                       // ikinci istek yazamaz
        Assert.Null(store.UpsertStockCountItem("s1", 1, "A", null, null, 1m, add: true, "u")); // POSTING'de okutma/düzeltme yok
        Assert.False(store.CancelStockCountSession("s1"));
        Assert.True(store.AbortStockCountPost("s1"));                                            // WOLVOX hatası: geri alındı → yeniden denenebilir
        Assert.Equal(StockCountStatus.Open, store.GetStockCountSession("s1")!.Status);

        Assert.True(store.TryBeginStockCountPost("s1"));
        Assert.True(store.FinishStockCountPost("s1", 37, "2 satır, evrak SH08336–SH08337"));
        var posted = store.GetStockCountSession("s1")!;
        Assert.Equal((StockCountStatus.Posted, 37L), (posted.Status, posted.WolvoxCountId));
        Assert.NotNull(posted.PostedAt);
        Assert.False(store.TryBeginStockCountPost("s1"));
        Assert.False(store.AbortStockCountPost("s1"));                                           // işlenmiş oturum geri açılamaz
        Assert.False(store.RemoveStockCountItem("s1", 1));
    }

    // ---- tersine sayım ----
    [Fact]
    public void Ters_HedefAdet_SimdikiBakiyeMinusOrijinalFark_YeniFarkOrijinalinTersi()
    {
        // fiş: stok 1'e +5 yazılmıştı (şimdi bakiye 7 → hedef 2), stok 2'ye −3 yazılmıştı (şimdi 4 → hedef 7)
        var r = StockCountReversalPlanner.Plan(
            [new ReversalSource(1, "A", 5m), new ReversalSource(2, "B", -3m), new ReversalSource(3, "C", 0m)],
            new Dictionary<long, decimal> { [1] = 7m, [2] = 4m, [3] = 9m });
        Assert.Empty(r.Errors);
        Assert.Equal(new[] { (1L, 2m), (2L, 7m) }, r.Items.Select(i => (i.StockId, i.Counted)));   // fark 0 satır alınmaz
        // yeni fark = hedef − şimdiki = −orijinal fark
        Assert.Equal(new[] { -5m, 3m }, r.Items.Select(i => i.Counted - (i.StockId == 1 ? 7m : 4m)));
    }

    [Fact]
    public void Ters_BakiyeFarkiGeriAlamayacakKadarAzaldiysaHepsiReddedilir()
    {
        // stok 1'e +5 yazılmış ama sonra 3 satılmış: bakiye 2 → hedef −3 (eksi sayım olamaz); ya hepsi ya hiçbiri
        var r = StockCountReversalPlanner.Plan([new ReversalSource(1, "A", 5m), new ReversalSource(2, "B", 1m)],
            new Dictionary<long, decimal> { [1] = 2m, [2] = 10m });
        Assert.Single(r.Errors);
        Assert.Contains("A: geri alınamaz", r.Errors[0]);
        Assert.Empty(r.Items);
        Assert.Contains("Geri alınacak fark yok", StockCountReversalPlanner.Plan([], new Dictionary<long, decimal>()).Errors.Single());
    }

    [Fact]
    public void Ters_BaslikAciklamasinaGeriAlinanFisYazilir()
    {
        var input = Input(new StockCountWriteLine(1, "A", "ADET", 3m, 0m, null)) with { HeaderNote = "geri alma: fiş 37" };
        Assert.Equal("Sayım Düzenleme (geri alma: fiş 37)", Lit(StockCountPlanBuilder.Build(input).RowsOf("STOK_SAYIM_SONUC").Single(), "ACIKLAMA"));
        Assert.Equal("Sayım Düzenleme", Lit(StockCountPlanBuilder.Build(Input(new StockCountWriteLine(1, "A", "ADET", 3m, 0m, null))).RowsOf("STOK_SAYIM_SONUC").Single(), "ACIKLAMA"));
    }

    [Fact]
    public void Oturum_TersSayimBaglantisi_BirKezIsaretlenir_AcikTaslakBulunur()
    {
        using var store = SubmissionStore.OpenInMemory();
        var now = DateTimeOffset.Now;
        store.InsertStockCountSession(new StockCountSession("orig", "T", "BELSA", StockCountStatus.Open, "u", now, now));
        store.UpsertStockCountItem("orig", 1, "A", null, null, 5m, add: true, "u");
        Assert.True(store.TryBeginStockCountPost("orig")); Assert.True(store.FinishStockCountPost("orig", 37, "x"));

        store.InsertStockCountSession(new StockCountSession("rev1", "Geri alma: T", "BELSA", StockCountStatus.Open, "u", now, now, ReversalOf: "orig"));
        Assert.Equal("rev1", Assert.Single(store.ListOpenReversalSessions("orig")).Id);
        Assert.Equal("orig", store.GetStockCountSession("rev1")!.ReversalOf);

        Assert.True(store.MarkStockCountReversed("orig", "rev1"));
        Assert.False(store.MarkStockCountReversed("orig", "rev2"));                    // ikinci kez geri alınamaz
        Assert.Equal("rev1", store.GetStockCountSession("orig")!.ReversedBy);
        Assert.False(store.MarkStockCountReversed("rev1", "x"));                        // işlenmemiş oturum geri alınmış sayılmaz
        Assert.True(store.CancelStockCountSession("rev1"));
        Assert.Empty(store.ListOpenReversalSessions("orig"));
    }

    private static object? Lit(PlanRow row, string col) => row.Columns.TryGetValue(col, out var v) && v is Literal l ? l.Value : null;
}
