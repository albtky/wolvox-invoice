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
}
