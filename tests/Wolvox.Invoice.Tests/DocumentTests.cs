using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Tests;

/// <summary>Sipariş / teklif: belge deposu (numara, durum, faturalama) ve toplamlar. Bellek içi SQLite; WOLVOX'a dokunmaz.</summary>
public class DocumentTests
{
    private static readonly DocumentLine[] Lines =
    [
        new("ST1", null, "869", "ADET", 3m, 1000m, false, 20m),
        new("ST2", "Özel ad", null, null, 1m, 120m, true, 20m),
    ];

    private static DocumentRecord Save(SubmissionStore s, string id, string type = DocumentType.Quote, int year = 2026, string? from = null)
    {
        var (te, tv, tg) = DocumentTotals.Compute(Lines);
        return s.SaveDocument(id, type, type == DocumentType.Quote ? DocumentStatus.Draft : DocumentStatus.Open, "PBE1", "ACME", new DateOnly(year, 11, 5), null, "TRY", "not",
            Lines, te, tv, tg, from, "u");
    }

    [Fact]
    public void Toplamlar_kdv_haric_ve_dahil_satirlardan_hesaplanir()
    {
        var (excl, vat, gross) = DocumentTotals.Compute(Lines);
        // 3 × 1000 = 3000 (+%20 = 3600); 120 KDV dahil → 100 hariç, 20 KDV
        Assert.Equal(3100m, excl);
        Assert.Equal(620m, vat);
        Assert.Equal(3720m, gross);
    }

    [Fact]
    public void Numara_tur_ve_yil_bazinda_artar_ve_ayni_kimlik_guncellenir()
    {
        using var s = SubmissionStore.OpenInMemory();
        Assert.Equal("TKL-2026-0001", Save(s, "a1").No);
        Assert.Equal("TKL-2026-0002", Save(s, "a2").No);
        Assert.Equal("SIP-2026-0001", Save(s, "o1", DocumentType.Order).No);
        Assert.Equal("TKL-2027-0001", Save(s, "a3", year: 2027).No);
        var again = Save(s, "a1");                                   // aynı kimlik: yeni numara yok, içerik güncellenir
        Assert.Equal("TKL-2026-0001", again.No);
        Assert.Equal(2, again.Lines.Count);
        Assert.Equal("Özel ad", again.Lines[1].Description);
        Assert.Equal(3, s.ListDocuments(DocumentType.Quote, null, null).Count);
    }

    [Fact]
    public void Liste_durum_ve_metin_suzgecleri_ve_tur_ayrimi()
    {
        using var s = SubmissionStore.OpenInMemory();
        Save(s, "a1"); Save(s, "a2"); Save(s, "o1", DocumentType.Order);
        Assert.True(s.SetDocumentStatus("a2", DocumentStatus.Sent, [DocumentStatus.Draft]));
        Assert.Single(s.ListDocuments(DocumentType.Quote, DocumentStatus.Sent, null));
        Assert.Single(s.ListDocuments(DocumentType.Order, null, null));
        Assert.Equal(2, s.ListDocuments(DocumentType.Quote, null, "acme").Count);
        Assert.Empty(s.ListDocuments(DocumentType.Quote, null, "yokboyle"));
        Assert.Single(s.ListDocuments(DocumentType.Quote, null, "TKL-2026-0001"));
        Assert.Empty(s.ListDocuments(DocumentType.Quote, null, "%"));   // LIKE joker karakteri düz metin sayılır
    }

    [Fact]
    public void Durum_degisimi_yalnizca_beklenen_durumdayken_olur()
    {
        using var s = SubmissionStore.OpenInMemory();
        Save(s, "a1");
        Assert.False(s.SetDocumentStatus("a1", DocumentStatus.Accepted, [DocumentStatus.Sent]));      // taslak, "gönderildi" beklenirken
        Assert.True(s.SetDocumentStatus("a1", DocumentStatus.Accepted, [DocumentStatus.Draft, DocumentStatus.Sent]));
        Assert.Equal(DocumentStatus.Accepted, s.GetDocument("a1")!.Status);
    }

    [Fact]
    public void Teklif_siparise_baglanir_ve_ikinci_kez_baglanamaz()
    {
        using var s = SubmissionStore.OpenInMemory();
        var q = Save(s, "q1");
        var o = Save(s, "o1", DocumentType.Order, from: q.Id);
        string[] ok = [DocumentStatus.Draft, DocumentStatus.Sent, DocumentStatus.Accepted];
        Assert.True(s.LinkQuoteToOrder("q1", "o1", ok));
        var quote = s.GetDocument("q1")!;
        Assert.Equal(DocumentStatus.Ordered, quote.Status);
        Assert.Equal("o1", quote.ToId);
        Assert.Equal("q1", s.GetDocument("o1")!.FromId);
        Assert.False(s.LinkQuoteToOrder("q1", "o1", ok));
    }

    [Fact]
    public void Belge_yalnizca_bir_kez_faturalanir()
    {
        using var s = SubmissionStore.OpenInMemory();
        Save(s, "a1");
        string[] ok = [DocumentStatus.Draft, DocumentStatus.Sent, DocumentStatus.Accepted];
        Assert.True(s.MarkDocumentInvoiced("a1", "WEB-abc", "PBE2026000000999", ok));
        var d = s.GetDocument("a1")!;
        Assert.Equal(DocumentStatus.Invoiced, d.Status);
        Assert.Equal("PBE2026000000999", d.InvoiceNo);
        Assert.NotNull(d.InvoicedAt);
        Assert.False(s.MarkDocumentInvoiced("a1", "WEB-xyz", "PBE2026000001000", ok));               // ikinci fatura işaretlenemez
        Assert.Equal("WEB-abc", s.GetDocument("a1")!.InvoiceExternalId);
    }
}
