using System.Globalization;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

public sealed class DocumentLineDto
{
    public string? StockCode { get; set; }
    /// <summary>Belgede görünecek ürün adı (boşsa stok kartı adı).</summary>
    public string? Description { get; set; }
    public decimal? Quantity { get; set; }
    public decimal? Price { get; set; }
    public bool PriceIncludesVat { get; set; }
    public decimal? VatRate { get; set; }
}

public sealed class DocumentInputDto
{
    /// <summary>İstemcinin ürettiği 32 hex kimlik: aynı kimlikle ikinci kayıt oluşmaz, içerik güncellenir.</summary>
    public string? Id { get; set; }
    /// <summary>"quote" (teklif) ya da "order" (sipariş).</summary>
    public string? Type { get; set; }
    public string? CustomerCode { get; set; }
    public string? Date { get; set; }
    public string? ValidUntil { get; set; }
    public string? PriceCurrency { get; set; }
    public string? Note { get; set; }
    public List<DocumentLineDto>? Lines { get; set; }
}

public sealed class DocumentStatusDto
{
    public string? Status { get; set; }
}

/// <summary>Satır toplamları (bilgi amaçlı; faturada WOLVOX hesabı geçerlidir): satır KDV hariç/dahil tutarı 2 hane.</summary>
public static class DocumentTotals
{
    public static (decimal Excl, decimal Vat, decimal Gross) Compute(IEnumerable<DocumentLine> lines)
    {
        decimal excl = 0, vat = 0, gross = 0;
        foreach (var l in lines)
        {
            decimal n, g;
            if (l.PriceIncludesVat)
            {
                g = Math.Round(l.Quantity * l.Price, 2, MidpointRounding.AwayFromZero);
                n = Math.Round(g / (1 + l.VatRate / 100m), 2, MidpointRounding.AwayFromZero);
            }
            else
            {
                n = Math.Round(l.Quantity * l.Price, 2, MidpointRounding.AwayFromZero);
                g = n + Math.Round(n * l.VatRate / 100m, 2, MidpointRounding.AwayFromZero);
            }
            excl += n; gross += g; vat += g - n;
        }
        return (excl, vat, gross);
    }
}

/// <summary>
/// Sipariş ve teklif (kullanıcı isteği 2026-11-05): cari + stok kartlarıyla belge hazırlama, durum takibi, tekliften siparişe çevirme ve
/// <b>faturaya aktarma</b>. Belgeler entegrasyonun kendi deposunda durur; WOLVOX'a HİÇBİR ŞEY yazılmaz (cari / stok yalnızca salt okunur doğrulanır).
/// Faturaya aktarma mevcut fatura sihirbazını doldurur; fatura onaylı akıştan kesilir ve kesilince belge <c>INVOICED</c> olur
/// (<see cref="CheckForInvoice"/> / <see cref="RecordInvoiced"/>; aynı belge iki kez faturalanamaz).
/// </summary>
public sealed partial class DocumentService(SubmissionStore store, WolvoxDirectory directory, IntegrationOptions options, WebUserStore users, ILogger<DocumentService> log)
{
    public const int MaxLines = 200;
    private static readonly string[] QuoteEditable = [DocumentStatus.Draft, DocumentStatus.Sent, DocumentStatus.Accepted];
    private static readonly string[] QuoteSettable = [DocumentStatus.Draft, DocumentStatus.Sent, DocumentStatus.Accepted, DocumentStatus.Rejected];
    private static readonly string[] OrderSettable = [DocumentStatus.Open, DocumentStatus.Cancelled];

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    private static string? TypeOf(string? t) => t?.Trim().ToLowerInvariant() switch { "quote" => DocumentType.Quote, "order" => DocumentType.Order, _ => null };

    private static string[] EditableStatuses(string type) => type == DocumentType.Quote ? QuoteEditable : [DocumentStatus.Open];
    private static string[] InvoiceableStatuses(string type) => type == DocumentType.Quote ? QuoteEditable : [DocumentStatus.Open];

    private static object Summary(DocumentRecord d) => new
    {
        d.Id, d.Type, d.No, d.Status, d.CustomerCode, d.CustomerName, d.Date, d.ValidUntil, d.PriceCurrency, d.Note, LineCount = d.Lines.Count,
        d.TotalExcl, d.TotalVat, d.TotalGross, d.FromId, d.ToId, d.InvoiceExternalId, d.InvoiceNo, d.InvoicedAt, d.CreatedBy, d.CreatedAt, d.UpdatedAt,
    };

    public object List(string? type, string? status, string? q)
    {
        var t = TypeOf(type);
        if (t is null) return Fail("VALIDATION_ERROR", "Tür 'quote' (teklif) ya da 'order' (sipariş) olmalı.");
        var q2 = q?.Trim();
        if (q2 is { Length: > 100 }) q2 = q2[..100];
        return new { Items = store.ListDocuments(t, string.IsNullOrWhiteSpace(status) ? null : status.Trim().ToUpperInvariant(), q2, 300).Select(Summary).ToList() };
    }

    public object Get(string id)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz belge kimliği.");
        return store.GetDocument(id!) is { } d ? new { Item = d } : Fail("NOT_FOUND", "Belge bulunamadı.");
    }

    /// <summary>Yeni belge oluşturur ya da (aynı kimlikle) düzenlenebilir durumdaki belgeyi günceller. Cari ve stoklar WOLVOX'ta aktif kart olmalı (salt okunur doğrulanır).</summary>
    public async Task<object> SaveAsync(DocumentInputDto i, string user, string? ip, CancellationToken ct)
    {
        if (i.Id is null || !IdPattern().IsMatch(i.Id)) return Fail("VALIDATION_ERROR", "Belge kimliği gerekli (32 hex).");
        var type = TypeOf(i.Type);
        if (type is null) return Fail("VALIDATION_ERROR", "Tür 'quote' (teklif) ya da 'order' (sipariş) olmalı.");
        var errors = new List<string>();

        if (!DateOnly.TryParseExact(i.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date)
            || date < DateOnly.FromDateTime(DateTime.Today).AddYears(-10) || date > DateOnly.FromDateTime(DateTime.Today).AddYears(1))
            errors.Add("Tarih yyyy-MM-dd biçiminde ve makul bir aralıkta olmalı.");
        DateOnly? validUntil = null;
        if (!string.IsNullOrWhiteSpace(i.ValidUntil))
        {
            if (!DateOnly.TryParseExact(i.ValidUntil.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var v)) errors.Add("Geçerlilik tarihi yyyy-MM-dd biçiminde olmalı.");
            else if (v < date) errors.Add("Geçerlilik tarihi belge tarihinden önce olamaz.");
            else validUntil = v;
        }
        var currency = i.PriceCurrency?.Trim().ToUpperInvariant() ?? "TRY";
        if (currency is not ("TRY" or "USD")) errors.Add("Para birimi 'TRY' ya da 'USD' olmalı.");
        var note = i.Note?.Trim();
        if (note is { Length: > 500 }) errors.Add("Not en fazla 500 karakter olabilir.");
        if (i.Lines is not { Count: > 0 }) errors.Add("En az bir ürün satırı gerekli.");
        else if (i.Lines.Count > MaxLines) errors.Add($"En fazla {MaxLines} satır eklenebilir.");

        var customer = string.IsNullOrWhiteSpace(i.CustomerCode) ? null : await directory.CustomerByCodeAsync(i.CustomerCode, ct);
        if (string.IsNullOrWhiteSpace(i.CustomerCode)) errors.Add("Cari seçilmedi.");
        else if (customer is null) return Fail("CUSTOMER_NOT_FOUND", $"Cari WOLVOX'ta bulunamadı ya da pasif: {i.CustomerCode.Trim()}");

        var lines = new List<DocumentLine>();
        if (errors.Count == 0)
        {
            var n = 0;
            foreach (var l in i.Lines!)
            {
                n++;
                if (string.IsNullOrWhiteSpace(l.StockCode)) { errors.Add($"{n}. satır: stok seçilmedi."); continue; }
                var stock = await directory.StockByCodeAsync(l.StockCode, ct);
                if (stock is null) { errors.Add($"{n}. satır: stok WOLVOX'ta bulunamadı ya da pasif ({l.StockCode.Trim()})."); continue; }
                if (l.Quantity is not { } q || q <= 0 || q > 1_000_000m || decimal.Round(q, 4) != q) { errors.Add($"{n}. satır: adet 0'dan büyük (en çok 4 ondalık) olmalı."); continue; }
                if (l.Price is not { } p || p < 0 || p > 1_000_000_000m || decimal.Round(p, 4) != p) { errors.Add($"{n}. satır: fiyat 0 ya da daha büyük (en çok 4 ondalık) olmalı."); continue; }
                if (l.VatRate is not { } vr || !options.AllowedVatRates.Contains(vr)) { errors.Add($"{n}. satır: KDV oranı geçersiz."); continue; }
                var desc = l.Description?.Trim();
                if (desc is { Length: > 250 }) { errors.Add($"{n}. satır: ürün adı en fazla 250 karakter olabilir."); continue; }
                lines.Add(new DocumentLine(stock.Code, string.IsNullOrEmpty(desc) || desc == stock.Name ? null : desc, stock.Barcode, stock.Unit, q, p, l.PriceIncludesVat, vr));
            }
        }
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());

        var existing = store.GetDocument(i.Id);
        if (existing is not null)
        {
            if (existing.Type != type) return Fail("VALIDATION_ERROR", "Belge türü değiştirilemez.");
            if (!EditableStatuses(type).Contains(existing.Status)) return Fail("NOT_EDITABLE", "Bu belge artık düzenlenemez (faturalanmış, siparişe çevrilmiş, reddedilmiş ya da iptal).");
        }
        var (te, tv, tg) = DocumentTotals.Compute(lines);
        var d = store.SaveDocument(i.Id, type, type == DocumentType.Quote ? DocumentStatus.Draft : DocumentStatus.Open, customer!.Code, customer.Name, date, validUntil,
            currency, string.IsNullOrEmpty(note) ? null : note, lines, te, tv, tg, null, user);
        users.Audit(user, existing is null ? "document_create" : "document_update", "OK", d.No, ip, $"{type} {customer.Code} {lines.Count} satır");
        log.LogInformation("Belge {Action}: {User} {No} {Customer}", existing is null ? "oluşturuldu" : "güncellendi", user, d.No, customer.Code);
        return new { Item = d };
    }

    /// <summary>Durum değiştirir (teklif: taslak / gönderildi / onaylandı / reddedildi; sipariş: açık / iptal). Faturalanmış ya da siparişe çevrilmiş belge değişmez.</summary>
    public object SetStatus(string id, DocumentStatusDto i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz belge kimliği.");
        var d = store.GetDocument(id!);
        if (d is null) return Fail("NOT_FOUND", "Belge bulunamadı.");
        var target = i.Status?.Trim().ToUpperInvariant();
        var allowed = d.Type == DocumentType.Quote ? QuoteSettable : OrderSettable;
        if (target is null || !allowed.Contains(target)) return Fail("VALIDATION_ERROR", "Bu belge türü için geçersiz durum.");
        // Etkin üretim iş emrine bağlı sipariş iptal edilemez (önce iş emri iptal edilir; üretimdeki iş emri iptal edilemediğinden sipariş de iptal edilemez)
        if (d.Type == DocumentType.Order && target == DocumentStatus.Cancelled && store.GetProdWorkOrderByOrder(d.Id) is { } wo && wo.Status != ProdWoStatus.Cancelled)
            return Fail("NOT_EDITABLE", $"{d.No} üretim iş emrine bağlı ({wo.No}): önce iş emrini iptal edin.");
        if (!store.SetDocumentStatus(id!, target, allowed)) return Fail("NOT_EDITABLE", "Bu belgenin durumu artık değiştirilemez (faturalanmış ya da siparişe çevrilmiş).");
        users.Audit(user, "document_status", "OK", d.No, ip, $"{d.Status} → {target}");
        return new { Item = store.GetDocument(id!) };
    }

    /// <summary>Teklifi siparişe çevirir: aynı cari ve satırlarla yeni açık sipariş; teklif ORDERED olur ve siparişe bağlanır.</summary>
    public object ToOrder(string id, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz belge kimliği.");
        var q = store.GetDocument(id!);
        if (q is null) return Fail("NOT_FOUND", "Belge bulunamadı.");
        if (q.Type != DocumentType.Quote) return Fail("VALIDATION_ERROR", "Yalnızca teklif siparişe çevrilebilir.");
        if (!QuoteEditable.Contains(q.Status)) return Fail("NOT_EDITABLE", "Bu teklif siparişe çevrilemez (faturalanmış, siparişe çevrilmiş ya da reddedilmiş).");
        var orderId = Guid.NewGuid().ToString("N");
        var note = string.IsNullOrWhiteSpace(q.Note) ? $"Teklif {q.No}" : $"Teklif {q.No} · {q.Note}";
        var order = store.SaveDocument(orderId, DocumentType.Order, DocumentStatus.Open, q.CustomerCode, q.CustomerName, DateOnly.FromDateTime(DateTime.Today), null,
            q.PriceCurrency, note.Length > 500 ? note[..500] : note, q.Lines, q.TotalExcl, q.TotalVat, q.TotalGross, q.Id, user);
        if (!store.LinkQuoteToOrder(q.Id, orderId, QuoteEditable))
            return Fail("NOT_EDITABLE", "Teklif başka bir yerde değiştirilmiş; sayfayı yenileyip tekrar deneyin.");
        users.Audit(user, "document_to_order", "OK", q.No, ip, order.No);
        return new { Item = order, Quote = store.GetDocument(q.Id) };
    }

    /// <summary>Faturaya aktarılabilir mi (belge var ve uygun durumda)? Hata metni ya da null. WOLVOX'a yazmadan önce çağrılır.</summary>
    public string? CheckForInvoice(string id)
    {
        if (!IdPattern().IsMatch(id ?? "")) return "Geçersiz belge kimliği.";
        var d = store.GetDocument(id!);
        if (d is null) return "Sipariş / teklif bulunamadı.";
        if (d.Status == DocumentStatus.Invoiced) return $"{d.No} zaten faturalanmış" + (d.InvoiceNo is null ? "." : $" (fatura {d.InvoiceNo}).");
        if (!InvoiceableStatuses(d.Type).Contains(d.Status)) return $"{d.No} bu durumda faturalanamaz.";
        // Üretim iş emrine bağlı sipariş: sevkiyat kaydı girilmeden faturalanamaz (sevkiyat sonrası faturalama)
        if (store.GetProdWorkOrderByOrder(d.Id) is { } wo && store.ProdTotalsOf(wo.Id).Shipped <= 0)
            return $"{d.No} üretim iş emrine bağlı ({wo.No}): sevkiyat kaydı girilmeden faturalanamaz.";
        return null;
    }

    /// <summary>Fatura WOLVOX'a yazıldı: belgeyi INVOICED yapar. Başarısızsa false (fatura yine de kesilmiştir; kullanıcıya uyarı verilir).</summary>
    public bool RecordInvoiced(string id, string externalId, string? invoiceNo, string user)
    {
        try
        {
            var d = store.GetDocument(id);
            if (d is null) return false;
            if (d.Status == DocumentStatus.Invoiced) return d.InvoiceExternalId == externalId;   // aynı faturanın yeniden denemesi
            var ok = store.MarkDocumentInvoiced(id, externalId, invoiceNo, InvoiceableStatuses(d.Type));
            if (ok) users.Audit(user, "document_invoiced", "OK", d.No, null, $"{externalId} {invoiceNo}");
            else log.LogWarning("Belge faturalandı işaretlenemedi (durum değişmiş): {Id}", id);
            return ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Belge faturalandı işaretlenemedi ({Type}): {Id}", ex.GetType().Name, id);
            return false;
        }
    }
}
