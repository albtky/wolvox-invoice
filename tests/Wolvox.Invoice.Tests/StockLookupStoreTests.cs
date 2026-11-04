using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Tests;

/// <summary>Sayım → Stok ara: bir stokun geçtiği sayım oturumları (bellek içi SQLite). WOLVOX'a dokunmaz.</summary>
public class StockLookupStoreTests
{
    private static StockCountSession Session(string id, string title, string depo, DateTimeOffset at) =>
        new(id, title, depo, "OPEN", "tester", at, at, 0, 0m, null, null, null, null, null);

    [Fact]
    public void Stokun_gectigi_sayimlar_yeni_once_listelenir()
    {
        using var store = SubmissionStore.OpenInMemory();
        var t0 = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        store.InsertStockCountSession(Session("s1", "Ekim sayımı", "MERKEZ", t0));
        store.InsertStockCountSession(Session("s2", "Kasım sayımı", "ŞUBE", t0.AddDays(30)));
        store.InsertStockCountSession(Session("s3", "Başka", "MERKEZ", t0.AddDays(31)));
        store.UpsertStockCountItem("s1", 11, "ST11", "Acer", "869", 5m, false, "u");
        store.UpsertStockCountItem("s2", 11, "ST11", "Acer", "869", 7m, false, "u");
        store.UpsertStockCountItem("s3", 99, "ST99", "Diğer", "870", 1m, false, "u");

        var list = store.ListStockCountOccurrences(11);
        Assert.Equal(new[] { "s2", "s1" }, list.Select(o => o.SessionId));
        Assert.Equal(7m, list[0].Counted);
        Assert.Equal("ŞUBE", list[0].Depo);
        Assert.Empty(store.ListStockCountOccurrences(12345));
    }

    [Fact]
    public void Sayim_silinir_listeden_kalkar_ve_geri_alinir()
    {
        using var store = SubmissionStore.OpenInMemory();
        var t0 = new DateTimeOffset(2026, 10, 1, 10, 0, 0, TimeSpan.Zero);
        store.InsertStockCountSession(Session("s1", "Sayım 1", "MERKEZ", t0));
        store.InsertStockCountSession(Session("s2", "Sayım 2", "ŞUBE", t0.AddDays(1)));
        store.UpsertStockCountItem("s1", 11, "ST11", "Acer", "869", 5m, false, "u");

        Assert.True(store.SoftDeleteStockCountSession("s1", "emrullah"));
        Assert.False(store.SoftDeleteStockCountSession("s1", "emrullah"));          // zaten silinmiş
        Assert.Equal(new[] { "s2" }, store.ListStockCountSessions().Select(x => x.Id));
        Assert.Null(store.GetStockCountSession("s1"));                              // silinmiş oturumda işlem yapılamaz
        Assert.Empty(store.ListStockCountOccurrences(11));                          // Stok ara'da da görünmez
        var d = Assert.Single(store.ListDeletedStockCountSessions());
        Assert.Equal("s1", d.Session.Id);
        Assert.Equal("emrullah", d.DeletedBy);
        Assert.Single(store.ListStockCountItems("s1"));                             // satırlar silinmez

        Assert.True(store.RestoreStockCountSession("s1"));
        Assert.False(store.RestoreStockCountSession("s1"));
        Assert.Equal(2, store.ListStockCountSessions().Count);
        Assert.NotNull(store.GetStockCountSession("s1"));
        Assert.Empty(store.ListDeletedStockCountSessions());
    }

    [Fact]
    public void Yazimi_suren_sayim_silinemez()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.InsertStockCountSession(Session("s1", "Sayım", "MERKEZ", DateTimeOffset.Now));
        store.UpsertStockCountItem("s1", 11, "ST11", "Acer", "869", 5m, false, "u");
        Assert.True(store.TryBeginStockCountPost("s1"));
        Assert.False(store.SoftDeleteStockCountSession("s1", "u"));
    }
}
