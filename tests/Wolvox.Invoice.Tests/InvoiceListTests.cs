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

    [Fact]
    public void HideSubmission_ListedenKalkar_AmaKayitVeIdempotencyKalir()
    {
        using var store = SubmissionStore.OpenInMemory();
        store.TryReserve("WEB-a", "h1", "{}");
        store.MarkCreated("WEB-a", 101, "PBE1");
        store.TryReserve("WEB-b", "h2");                                     // WOLVOX'a yazılmamış: gizlenemez
        store.TryReserve("WEB-c", "h3");
        store.MarkCreated("WEB-c", 103, "PBE3");

        Assert.False(store.HideSubmission("WEB-b", "ali", DateTimeOffset.UtcNow));
        Assert.False(store.HideSubmission("yok", "ali", DateTimeOffset.UtcNow));
        Assert.True(store.HideSubmission("WEB-a", "ali", DateTimeOffset.UtcNow));
        Assert.False(store.HideSubmission("WEB-a", "ali", DateTimeOffset.UtcNow));   // ikinci kez: değişiklik yok

        Assert.Equal(new[] { "WEB-c" }, store.ListWritten("WEB-", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10).Select(r => r.Record.ExternalId));
        // WOLVOX tarafı listelerinde "bizim fatura" ayrımı için gizlenmişler de görünür
        Assert.Equal(2, store.ListWritten("WEB-", DateTimeOffset.MinValue, DateTimeOffset.MaxValue, 10, includeHidden: true).Count);
        // kayıt silinmedi: aynı external_id yine "zaten var"
        Assert.NotNull(store.Get("WEB-a"));
        Assert.Equal(ReserveOutcome.Duplicate, store.TryReserve("WEB-a", "h1", "{}").Outcome);
    }

    [Theory]
    [InlineData("CANCELLED - SUCCEED", true)]     // portalda silinen taslak (PBA…009, 2026-10-01)
    [InlineData("cancelled - succeed", true)]
    [InlineData("DELETED - SUCCEED", true)]
    [InlineData("DRAFT - SUCCEED", false)]         // taslak duruyor
    [InlineData("SENT - SUCCEED", false)]          // GİB'e gönderilmiş
    [InlineData("", false)]
    [InlineData(null, false)]
    public void EdmTaslagiSilinmisMi_YalnizcaIptalDurumlari(string? status, bool gone) =>
        Assert.Equal(gone, Wolvox.Invoice.Api.Web.WebInvoiceService.EdmDraftGone(status));

    [Fact]
    public void GibCanliSorgu_AktifEtiketliFaturaKullanicisi()
    {
        var now = new DateTime(2026, 10, 20);
        Wolvox.Invoice.Edm.Generated.GIBUSER U(string id, string? doc = null, string? removed = null) => new() { IDENTIFIER = id, DOCUMENTTYPE = doc, ALIAS_REMOVAL_TIME = removed };
        bool Active(string id, params Wolvox.Invoice.Edm.Generated.GIBUSER[] users) => Wolvox.Invoice.Edm.EdmReadClient.IsActiveInvoiceUser(users, id, now);

        Assert.False(Active("111"));                                                      // boş yanıt: mükellef değil
        Assert.True(Active("29134321904", U("29134321904")));                             // belge türü boş (EDM'nin gerçek yanıtı)
        Assert.True(Active("29134321904", U("29134321904", "Invoice")));
        Assert.False(Active("29134321904", U("29134321904", "DespatchAdvice")));          // yalnızca irsaliye
        Assert.False(Active("29134321904", U("99999999999")));                            // başka kimlik
        Assert.False(Active("29134321904", U("29134321904", null, "2025-01-01T00:00:00"))); // etiket kaldırılmış
        Assert.True(Active("29134321904", U("29134321904", null, "2030-01-01T00:00:00")));  // kaldırma ileride
        Assert.True(Active("29134321904", U("29134321904", null, "2025-01-01T00:00:00"), U("29134321904"))); // biri hâlâ aktif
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

    [Theory]
    [InlineData("0532 123 45 67", "905321234567")]
    [InlineData("532-123-4567", "905321234567")]
    [InlineData("+90 (532) 123 45 67", "905321234567")]
    [InlineData("0090 532 123 45 67", "905321234567")]
    [InlineData("+49 151 23456789", "4915123456789")]
    [InlineData("0532 123 45", null)]
    [InlineData("90532123456", null)]
    public void WhatsappNumarasi_PhpIleAyniBicim(string raw, string? expected) =>
        Assert.Equal(expected, WebUserStore.NormalizePhone(raw));

    [Fact]
    public void WhatsappNumarasi_SaklanirMaskelenirKaldirilir()
    {
        using var users = WebUserStore.OpenInMemory();
        users.Create("kasa", null, "Uzun-ve-guclu-sifre-42", null);
        var stamp = users.Find("kasa")!.SecurityStamp;
        users.SetWhatsappPhone("kasa", "0532 123 45 67");
        Assert.Equal("905321234567", users.WhatsappPhone("kasa"));
        Assert.NotEqual(stamp, users.Find("kasa")!.SecurityStamp);   // açık oturumlar düşer
        Assert.Equal("+90 *** *** ** 67", WebUserStore.MaskPhone("905321234567"));
        Assert.Throws<ArgumentException>(() => users.SetWhatsappPhone("kasa", "123"));
        users.SetWhatsappPhone("kasa", null);
        Assert.Null(users.WhatsappPhone("kasa"));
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

/// <summary>Faturalar sayfası "WOLVOX'tan gönderilenler": WOLVOX kaydı → liste satırı, kimlik ve PDF anahtarı.</summary>
public class WolvoxSentInvoiceListTests
{
    private static Wolvox.Invoice.Adapters.Wolvox.Write.WolvoxWriteContextReader.SentInvoice Sent(
        string? guid = "{aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee}", string? eNo = "PBE2026000000440", int? account = 1, bool cancelled = false) =>
        new(16050, "PBE2026000000440", new DateTime(2026, 10, 6, 14, 5, 0), "CR00413", "ÖRNEK A.Ş.", 1180.50m, 24.0m, account,
            guid, eNo, new DateTime(2026, 10, 6, 14, 7, 30), "emrullahyz", 1, cancelled);

    [Fact]
    public void FromWolvox_SatirAlanlari()
    {
        var x = Wolvox.Invoice.Api.Web.WebInvoiceService.FromWolvox(Sent());
        Assert.Equal("WX-16050", x.ExternalId);
        Assert.Equal(new DateOnly(2026, 10, 6), x.InvoiceDate);
        Assert.Equal(new DateTime(2026, 10, 6, 14, 7, 30), x.CutAt.DateTime);   // gönderim anı
        Assert.Equal("emrullahyz", x.Username);
        Assert.Equal(("CR00413", "ÖRNEK A.Ş."), (x.CustomerCode, x.CustomerName));
        Assert.Equal(1180.50m, x.Total);
        Assert.Equal("TRY", x.DocumentCurrency);
        Assert.Null(x.TotalUsd);
        Assert.Equal("PBE2026000000440", x.InvoiceNo);
        Assert.True(x.HasPdf);
        Assert.Equal(2, x.WolvoxEInvoiceStatus);
        Assert.Equal("WOLVOX", x.Source);
        Assert.False(x.Cancelled);
    }

    [Fact]
    public void FromWolvox_UsdBelge_DolarToplami()
    {
        var x = Wolvox.Invoice.Api.Web.WebInvoiceService.FromWolvox(Sent(account: 2));
        Assert.Equal("USD", x.DocumentCurrency);
        Assert.Equal(24.0m, x.TotalUsd);
    }

    [Fact]
    public void FromWolvox_GuidVeGibNoYoksaPdfYok()
    {
        // FATURA_NO da GİB biçiminde değilse (iç no) EDM'de aranacak anahtar kalmaz
        var w = Sent(guid: null, eNo: null) with { InvoiceNo = "008712" };
        Assert.False(Wolvox.Invoice.Api.Web.WebInvoiceService.FromWolvox(w).HasPdf);
    }

    [Theory]
    [InlineData("WX-16050", 16050L)]
    [InlineData("WX-0", null)]
    [InlineData("WX-", null)]
    [InlineData("WX-12a", null)]
    [InlineData("WX--5", null)]
    [InlineData("WX-1234567890123", null)]   // 13 hane: sınır dışı
    [InlineData("WEB-16050", null)]
    public void WolvoxListId(string id, long? expected) =>
        Assert.Equal(expected, Wolvox.Invoice.Api.Web.WebInvoiceService.WolvoxListId(id));
}

/// <summary>Gelen Faturalar: EDM başlığı → liste satırı (yalnızca başlık okunur).</summary>
public class IncomingInvoiceTests
{
    private static Wolvox.Invoice.Edm.Generated.INVOICE Inv(string? uuid = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee", string? response = null) => new()
    {
        ID = "ABC2026000000123",
        UUID = uuid,
        HEADER = new Wolvox.Invoice.Edm.Generated.INVOICEHEADER
        {
            SENDER = "1234567890", SUPPLIER = "TEDARİKÇİ A.Ş.",
            ISSUE_DATE = new DateTime(2026, 10, 7), CDATE = new DateTime(2026, 10, 7, 16, 20, 0),
            PAYABLE_AMOUNT = new Wolvox.Invoice.Edm.Generated.AmountType { Value = 2400.50m, currencyID = Wolvox.Invoice.Edm.Generated.CurrencyCodeContentType.TRY },
            PROFILEID = "TICARIFATURA", INVOICE_TYPE = "SATIS", RESPONSE_CODE = response,
            STATUS = "RECEIVE - SUCCEED", STATUS_DESCRIPTION = "",
        },
    };

    [Fact]
    public void Baslik_Alanlari()
    {
        var x = Wolvox.Invoice.Api.Web.WebInvoiceService.IncomingDto(Inv());
        Assert.Equal("ABC2026000000123", x.InvoiceNo);
        Assert.Equal(new DateOnly(2026, 10, 7), x.IssueDate);
        Assert.Equal(("1234567890", "TEDARİKÇİ A.Ş."), (x.SenderTaxId, x.SenderName));
        Assert.Equal((2400.50m, "TRY"), (x.Amount, x.Currency));
        Assert.Equal(("TICARIFATURA", "SATIS"), (x.Profile, x.InvoiceType));
        Assert.Null(x.Response);                        // ticari: yanıt bekliyor
        Assert.Equal("RECEIVE - SUCCEED", x.Status);    // açıklama boşsa durum kodu
        Assert.True(x.HasPdf);
    }

    [Fact]
    public void UuidYoksaPdfYok_YanitVarsaTasinir()
    {
        var x = Wolvox.Invoice.Api.Web.WebInvoiceService.IncomingDto(Inv(uuid: null, response: "ACCEPT"));
        Assert.False(x.HasPdf);
        Assert.Equal("ACCEPT", x.Response);
    }
}
