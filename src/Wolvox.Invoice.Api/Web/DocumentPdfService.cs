using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Api.Print;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Teklif / Sipariş çıktısı (PDF): kayıttaki belgeyi, kaydın ait olduğu ŞİRKETİN profilini (logo, unvan, adres, vergi, IBAN) ve WOLVOX cari kartını (adres, vergi dairesi, iletişim;
/// salt okunur, okunamazsa çıktı yine üretilir) birleştirip tek ortak şablonla (<see cref="DocumentPrintTemplate"/>) PDF üretir. "Yazdır" ve "PDF İndir" bu AYNI dosyayı kullanır.
/// Şirket sınırı: servis şirket başına kapsayıcıdan gelir (X-Company), belge yalnızca o şirketin deposundan okunur. WOLVOX'a hiçbir şey yazılmaz.
/// </summary>
public sealed partial class DocumentPdfService(SubmissionStore store, CompanyProfileService profiles, WolvoxDirectory directory, ICustomerContactReader contacts, WebUserStore users,
    ILogger<DocumentPdfService> log)
{
    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();

    private static WebInvoiceService.PdfResult Fail(int status, string code, string message) => new(null, "", code, message, status);

    /// <summary>Belgenin çıktı modeli (PDF'ten bağımsız; testler ve önizleme bunu kullanır).</summary>
    public async Task<DocumentPrintModel> BuildModelAsync(DocumentRecord d, CancellationToken ct)
    {
        // ürün adları (satırda özel ad yoksa stok kartı adı): okunamazsa stok kodu yazılır
        var names = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            foreach (var code in d.Lines.Select(l => l.StockCode).Distinct(StringComparer.Ordinal))
                if (await directory.StockByCodeAsync(code, ct) is { } s) names[code] = s.Name;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Stok adları okunamadı ({Type}); stok kodları yazılacak.", ex.GetType().Name); }

        var lines = new List<PrintLine>();
        var n = 0;
        foreach (var l in d.Lines)
        {
            n++;
            var a = DocumentTotals.Line(l);
            lines.Add(new PrintLine(n, l.StockCode, l.Description ?? (names.TryGetValue(l.StockCode, out var nm) ? nm : l.StockCode), l.Quantity, l.Unit, a.UnitPriceExcl,
                l.DiscountRate, a.DiscountExcl, l.VatRate, a.Vat, a.NetExcl));
        }
        var t = DocumentTotals.Detail(d.Lines);
        var totals = new PrintTotals(t.Subtotal, t.Discount, t.NetBase, t.VatGroups.Select(g => new PrintVatGroup(g.Rate, g.Base, g.Vat)).ToList(), t.Vat, t.Grand);

        return new DocumentPrintModel(d.Type == DocumentType.Order ? DocumentPrintKind.Order : DocumentPrintKind.Quote, d.No, d.Date, d.ValidUntil, d.PriceCurrency == "USD" ? "USD" : "TRY",
            profiles.ResolveForPrint(), await CustomerAsync(d, ct), lines, totals, d.Note);
    }

    private async Task<PrintCustomer> CustomerAsync(DocumentRecord d, CancellationToken ct)
    {
        string? taxNo = null;
        CustomerContact? contact = null;
        try
        {
            if (await directory.CustomerByCodeAsync(d.CustomerCode, ct) is { } c)
            {
                taxNo = c.TaxNumber ?? c.TcNumber;
                contact = await contacts.ReadAsync(c.Id, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Cari bilgisi okunamadı ({Type}); yalnızca ünvan yazılacak: {Customer}", ex.GetType().Name, d.CustomerCode);
        }
        return new PrintCustomer(d.CustomerName, contact?.Address, contact?.TaxOffice, taxNo, contact?.Phone, contact?.Email);
    }

    /// <summary>PDF (ve dosya adı) ya da Türkçe hata. Kayıt bulunamazsa 404, PDF üretilemezse 500 + anlaşılır mesaj.</summary>
    public async Task<WebInvoiceService.PdfResult> BuildAsync(string id, string user, string? ip, CancellationToken ct)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail(400, "VALIDATION_ERROR", "Geçersiz belge kimliği.");
        var d = store.GetDocument(id!);
        if (d is null) return Fail(404, "NOT_FOUND", "Teklif / sipariş bulunamadı (silinmiş olabilir). Listeyi yenileyip tekrar deneyin.");
        try
        {
            var model = await BuildModelAsync(d, ct);
            var bytes = DocumentPrintTemplate.Render(model);
            users.Audit(user, "document_pdf", "OK", d.No, ip);
            return new WebInvoiceService.PdfResult(bytes, PrintFormat.FileName(model.Kind, d.No, d.CustomerName));
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            log.LogError(ex, "Belge PDF'i üretilemedi: {No}", d.No);
            users.Audit(user, "document_pdf", "FAILED", d.No, ip, ex.GetType().Name);
            return Fail(500, "PDF_FAILED", "PDF oluşturulamadı. Lütfen tekrar deneyin; sorun sürerse yöneticinize bildirin.");
        }
    }
}
