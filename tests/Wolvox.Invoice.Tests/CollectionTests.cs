using Wolvox.Invoice.Adapters.Wolvox.Collection;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Tests;

/// <summary>Cari tahsilat / tediye plan oluşturucu (saf fonksiyon) ve işlem deposu (bellek içi SQLite). WOLVOX'a dokunmaz.</summary>
public class CollectionTests
{
    private static readonly InvoiceCounter Ch = new(3, "CH", 5, "CH", null, null);
    private static readonly DateTime At = new(2026, 8, 4, 17, 47, 4, 342);
    private static readonly DateTime Rec = new(2026, 10, 7, 17, 47, 4, 342);

    private static CollectionInput Input(CollectionKind kind, decimal tl = 4000m, ExchangeRate? rate = null, decimal? fx = null) =>
        new(kind, 753, "PRODOS", At, Rec, "emrullahyz", "ödeme", tl, rate, fx, Ch);

    private static object? Val(PlanRow row, string col) => WolvoxPlanExecutor.Resolve(row.Columns[col],
        new Dictionary<string, long> { [CollectionPlanBuilder.CustomerAlias] = 26190, [CollectionPlanBuilder.CashAlias] = 8563, [CollectionPlanBuilder.CounterAlias] = 7190 });

    [Fact]
    public void Tahsilat_Tl_CarihrAlacak_KasaGirisi_AyniEvrakNo()
    {
        var plan = CollectionPlanBuilder.Build(Input(CollectionKind.Collection));
        var ch = plan.RowsOf("CARIHR").Single();
        var kh = plan.RowsOf("KASAHR").Single();
        Assert.Equal(4000m, Val(ch, "KPB_ATUT"));
        Assert.False(ch.Columns.ContainsKey("KPB_BTUT"));
        Assert.Equal(4000m, Val(kh, "KPB_GLTUT"));
        Assert.False(kh.Columns.ContainsKey("KPB_GDTUT"));
        Assert.Equal("CH07190", Val(ch, "EVRAK_NO"));
        Assert.Equal("CH07190", Val(kh, "EVRAK_NO"));
        Assert.Equal(3, Val(ch, "ISLEM_TURU"));
        Assert.Equal(26190L, Val(kh, "BLCHKODU"));
        Assert.Equal("PRODOS", Val(ch, "KASA_ADI"));
        Assert.False(ch.Columns.ContainsKey("ENTEGRASYON"));   // faturaya bağlı değil
        Assert.False(ch.Columns.ContainsKey("DOVIZ_KULLAN"));
    }

    [Fact]
    public void Tediye_CarihrBorc_KasaCikisi()
    {
        var plan = CollectionPlanBuilder.Build(Input(CollectionKind.Payment, 5500m));
        var ch = plan.RowsOf("CARIHR").Single();
        var kh = plan.RowsOf("KASAHR").Single();
        Assert.Equal(5500m, Val(ch, "KPB_BTUT"));
        Assert.False(ch.Columns.ContainsKey("KPB_ATUT"));
        Assert.Equal(5500m, Val(kh, "KPB_GDTUT"));
        Assert.False(kh.Columns.ContainsKey("KPB_GLTUT"));
    }

    [Fact]
    public void Zamanlar_CarihrMilisaniyeli_KasahrSaniye_VadeGunBasi()
    {
        var plan = CollectionPlanBuilder.Build(Input(CollectionKind.Collection));
        var ch = plan.RowsOf("CARIHR").Single();
        var kh = plan.RowsOf("KASAHR").Single();
        Assert.Equal(At, Val(ch, "TARIHI"));
        Assert.Equal(At.Date, Val(ch, "VADESI"));
        Assert.Equal(Rec, Val(ch, "KAYIT_TARIHI"));
        Assert.Equal(new DateTime(2026, 8, 4, 17, 47, 4), Val(kh, "TARIHI"));
        Assert.Equal(new DateTime(2026, 10, 7, 17, 47, 4), Val(kh, "KAYIT_TARIHI"));
    }

    [Fact]
    public void Doviz_TahsilatTediye_DovizAlanlariIkiSatirda()
    {
        var rate = new ExchangeRate("$", 45.2714m, 45.2714m, At);
        var c = CollectionPlanBuilder.Build(Input(CollectionKind.Collection, 307706m, rate, 6796.9181m));
        var ch = c.RowsOf("CARIHR").Single();
        var kh = c.RowsOf("KASAHR").Single();
        Assert.Equal(1, Val(ch, "DOVIZ_KULLAN"));
        Assert.Equal("$", Val(ch, "DOVIZ_BIRIMI"));
        Assert.Equal(45.2714m, Val(ch, "DOVIZ_SATIS"));
        Assert.Equal(6796.9181m, Val(ch, "DVZ_ATUT"));
        Assert.Equal(6796.9181m, Val(kh, "DVZ_GLTUT"));
        Assert.Equal(1, Val(kh, "DOVIZ_KULLAN"));

        var p = CollectionPlanBuilder.Build(Input(CollectionKind.Payment, 5500m, rate, 121.4m));
        Assert.Equal(121.4m, Val(p.RowsOf("CARIHR").Single(), "DVZ_BTUT"));
        Assert.Equal(121.4m, Val(p.RowsOf("KASAHR").Single(), "DVZ_GDTUT"));
    }

    /// <summary>Alınan paranın birimi (KPBDVZ) ile işlendiği cari hesabı (DOVIZ_HES_ISLE) birbirinden bağımsız.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void ParaBirimiVeCariHesabi_BagimsizYazilir(bool money, bool account)
    {
        var rate = new ExchangeRate("$", 50m, 50m, At);
        var plan = CollectionPlanBuilder.Build(Input(CollectionKind.Collection, 5000m, rate, 100m) with { MoneyForeign = money, AccountForeign = account });
        var ch = plan.RowsOf("CARIHR").Single();
        var kh = plan.RowsOf("KASAHR").Single();
        Assert.Equal(money ? 0 : 1, Val(ch, "KPBDVZ"));
        Assert.Equal(money ? 0 : 1, Val(kh, "KPBDVZ"));
        Assert.Equal(account, ch.Columns.ContainsKey("DOVIZ_HES_ISLE"));
        if (account) Assert.Equal(1, Val(ch, "DOVIZ_HES_ISLE"));
        Assert.False(kh.Columns.ContainsKey("DOVIZ_HES_ISLE"));
        Assert.Equal((5000m, 100m), ((decimal)Val(ch, "KPB_ATUT")!, (decimal)Val(ch, "DVZ_ATUT")!));
    }

    [Fact]
    public void DovizParaYaDaHesap_KurOlmadanReddedilir()
    {
        Assert.Throws<InvalidOperationException>(() => CollectionPlanBuilder.Build(Input(CollectionKind.Collection) with { MoneyForeign = true }));
        Assert.Throws<InvalidOperationException>(() => CollectionPlanBuilder.Build(Input(CollectionKind.Collection) with { AccountForeign = true }));
    }

    [Fact]
    public void DovizTakipliCariyeTl_YalnizcaDovizBirimiYazilir_KurVeDovizTutariYok()
    {
        var plan = CollectionPlanBuilder.Build(Input(CollectionKind.Collection) with { TlSymbol = "$" });
        var ch = plan.RowsOf("CARIHR").Single();
        var kh = plan.RowsOf("KASAHR").Single();
        Assert.Equal("$", Val(ch, "DOVIZ_BIRIMI"));
        Assert.Equal("$", Val(kh, "DOVIZ_BIRIMI"));
        Assert.False(ch.Columns.ContainsKey("DOVIZ_KULLAN"));
        Assert.False(ch.Columns.ContainsKey("DVZ_ATUT"));
        Assert.False(kh.Columns.ContainsKey("DVZ_GLTUT"));
        Assert.False(ch.Columns.ContainsKey("DOVIZ_SATIS"));
    }
    [Fact]
    public void Plan_UcGeneratorAlir_SayacCariHareketVeKasaIcin()
    {
        var plan = CollectionPlanBuilder.Build(Input(CollectionKind.Collection));
        Assert.Contains(("CARIHR_GEN", CollectionPlanBuilder.CustomerAlias), plan.Generators);
        Assert.Contains(("KASAHR_GEN", CollectionPlanBuilder.CashAlias), plan.Generators);
        Assert.Contains(("SAYAC_CH_3_GEN", CollectionPlanBuilder.CounterAlias), plan.Generators);
    }

    [Fact]
    public void Plan_SifirTutarVeYarimDovizReddedilir()
    {
        Assert.Throws<InvalidOperationException>(() => CollectionPlanBuilder.Build(Input(CollectionKind.Collection, 0m)));
        Assert.Throws<InvalidOperationException>(() => CollectionPlanBuilder.Build(Input(CollectionKind.Collection, 100m, new ExchangeRate("$", 1, 1, At), null)));
        Assert.Throws<InvalidOperationException>(() => CollectionPlanBuilder.Build(Input(CollectionKind.Collection, 100m, null, 2m)));
    }

    private static CollectionEntry Entry(string id, string kind = "collection") =>
        new(id, kind, 753, "PBE0753", "ACME", 4000m, null, null, null, "PRODOS", "ödeme", DateTimeOffset.Now, CollectionStatus.Posting, null, null, "u", DateTimeOffset.Now, null);

    [Fact]
    public void Depo_AyniIstemciKimligiIkinciKezBaslayamaz_SonrasiYazilir()
    {
        using var store = SubmissionStore.OpenInMemory();
        Assert.True(store.TryBeginCollection(Entry("a1")));
        Assert.False(store.TryBeginCollection(Entry("a1")));
        store.FinishCollection("a1", 26190, "CH07190", "2 satır");
        var e = store.GetCollection("a1")!;
        Assert.Equal((CollectionStatus.Posted, 26190L, "CH07190", 4000m), (e.Status, e.CariHrId, e.EvrakNo, e.AmountTl));
        Assert.Single(store.ListCollections(10));
    }

    [Fact]
    public void Depo_AbortKimligiSerbestBirakir_PostedSilinmez()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryBeginCollection(Entry("b1"));
        store.AbortCollection("b1");
        Assert.Null(store.GetCollection("b1"));
        Assert.True(store.TryBeginCollection(Entry("b1")));
        store.FinishCollection("b1", 1, "CH1", null);
        store.AbortCollection("b1");   // işlenmiş kayıt geri alınamaz
        Assert.NotNull(store.GetCollection("b1"));
    }

    [Fact]
    public void Depo_DovizTutarlariDecimalKorunur()
    {
        using var store = SubmissionStore.OpenInMemory();
        var e = Entry("c1", "payment") with { AmountTl = 133869.31m, AmountFx = 3436.1234m, Symbol = "$", Rate = 38.9605m, MoneyForeign = true, AccountForeign = false };
        store.TryBeginCollection(e);
        var r = store.GetCollection("c1")!;
        Assert.Equal((133869.31m, 3436.1234m, "$", 38.9605m, "payment"), (r.AmountTl, r.AmountFx, r.Symbol, r.Rate, r.Kind));
        Assert.Equal((true, false), (r.MoneyForeign!.Value, r.AccountForeign!.Value));
    }

    [Fact]
    public void Depo_SilmeYalnizcaIslenmisKayitIcinVeBirKez()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryBeginCollection(Entry("d1"));
        Assert.False(store.MarkCollectionDeleted("d1", "u"));   // henüz POSTING: silinemez
        store.FinishCollection("d1", 5, "CH5", null);
        Assert.True(store.MarkCollectionDeleted("d1", "emrullahyz"));
        Assert.False(store.MarkCollectionDeleted("d1", "emrullahyz"));
        var e = store.GetCollection("d1")!;
        Assert.Equal(("emrullahyz", true), (e.DeletedBy, e.DeletedAt is not null));
    }}
