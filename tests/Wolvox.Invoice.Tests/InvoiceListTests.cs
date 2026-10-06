using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Tests;

/// <summary>Faturalar sayfası: yalnızca WOLVOX'a yazılmış web kayıtları, kesen kullanıcı denetim kaydından.</summary>
public class InvoiceListTests
{
    [Fact]
    public void ListWritten_YalnizcaYazilmisVeOnekli_YenidenEskiye()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryReserve("WEB-a", "h1", "{}");
        store.MarkCreated("WEB-a", 101, "PBE1");
        store.TryReserve("WEB-b", "h2", "{\"x\":1}");                       // DRY_RUN: WOLVOX'a yazılmadı
        store.TryReserve("API-c", "h3");
        store.MarkCreated("API-c", 102, "PBE2");                               // API kaydı: web listesinde yok
        store.TryReserve("WEB-d", "h4");
        store.MarkCreated("WEB-d", 103, "PBE3");

        var all = store.ListWritten("WEB-", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10);
        Assert.Equal(new[] { "WEB-d", "WEB-a" }, all.Select(r => r.Record.ExternalId));
        Assert.Equal("{}", all[1].RequestJson);
        Assert.Equal(101, all[1].Record.WolvoxInvoiceId);

        Assert.Single(store.ListWritten("WEB-", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 1));
        Assert.Empty(store.ListWritten("WEB-", DateTimeOffset.UtcNow.AddDays(1), DateTimeOffset.MaxValue, 10));
        Assert.Empty(store.ListWritten("WEB-", DateTimeOffset.MinValue, DateTimeOffset.UtcNow.AddDays(-1), 10));
    }

    private static SubmissionRecord Rec(string? edmUuid = null, string? edmNo = null) =>
        new("WEB-a", "h", edmUuid is null ? InvoiceStatus.Created : InvoiceStatus.Completed, null, 16044, "008712",
            DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, edmUuid, edmNo);

    [Fact]
    public void PdfAnahtari_EntegrasyonYuklediyse_KendiEttni()
    {
        var key = Wolvox.Invoice.Api.Web.WebInvoiceService.PdfKey(Rec("11111111-1111-1111-1111-111111111111", "PBS2026000000128"), null);
        Assert.Equal(("PBS2026000000128", "11111111-1111-1111-1111-111111111111"), key);
    }

    [Theory]
    // WOLVOX'tan gönderildi (EFATURA_DURUM 2): ETTN WOLVOX'tan (küçük harf/süslü parantez normalize)
    [InlineData(2, "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}", "PDE2026000000001", "PDE2026000000001", "PDE2026000000001", "AAAAAAAA-BBBB-CCCC-DDDD-EEEEEEEEEEEE")]
    // GUID yok: GİB numarasıyla aranır
    [InlineData(2, null, null, "PBE2026000000433", "PBE2026000000433", null)]
    // Numara GİB biçiminde değil (WOLVOX iç no): aranacak anahtar yok
    [InlineData(2, null, null, "008712", null, null)]
    // Henüz gönderilmedi (EFATURA_DURUM 1): PDF yok
    [InlineData(1, "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", null, "008712", null, null)]
    public void PdfAnahtari_WolvoxtanGonderilmis(int durum, string? guid, string? eNo, string? faturaNo, string? expId, string? expUuid)
    {
        var st = new Wolvox.Invoice.Adapters.Wolvox.Write.WolvoxWriteContextReader.InvoiceState(faturaNo, durum, guid, eNo);
        Assert.Equal((expId, expUuid), Wolvox.Invoice.Api.Web.WebInvoiceService.PdfKey(Rec(), st));
    }

    [Fact]
    public void KesenKullanici_SonBasariliDenetimSatiri()
    {
        using var users = WebUserStore.OpenInMemory();
        users.Audit("ali", "invoice", "RATE_CHECK", "WEB-a");                 // hata: sayılmaz
        users.Audit("ali", "invoice", nameof(InvoiceStatus.Completed), "WEB-a");
        users.Audit("veli", "invoice", "DRY_RUN", "WEB-b");
        users.Audit("veli", "pdf", "OK", "WEB-a");                            // başka işlem

        var map = users.LatestByExternalId("invoice", new[] { "WEB-a", "WEB-b", "WEB-x" },
            new[] { nameof(InvoiceStatus.Created), nameof(InvoiceStatus.Completed), nameof(InvoiceStatus.EInvoicePending) });
        Assert.Single(map);
        Assert.Equal("ali", map["WEB-a"].Username);
        Assert.Equal(nameof(InvoiceStatus.Completed), map["WEB-a"].Result);
    }
}
