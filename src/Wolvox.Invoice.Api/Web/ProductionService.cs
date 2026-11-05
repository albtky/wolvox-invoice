using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

public sealed class ProdMaterialInput
{
    public string? StockCode { get; set; }
    public decimal? Required { get; set; }
}

/// <summary>Üretim modülü istek gövdesi (tüm eylemler için ortak; her eylem yalnızca ihtiyacı olan alanları okur ve doğrular).</summary>
public sealed class ProdInput
{
    public string? Id { get; set; }
    public string? ClientId { get; set; }
    // talep
    public string? CustomerCode { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public decimal? Quantity { get; set; }
    public string? Unit { get; set; }
    public string? Description { get; set; }
    // inceleme / maliyet / teklif / karar
    public bool? Feasible { get; set; }
    public string? Note { get; set; }
    public decimal? EstimatedCost { get; set; }
    public decimal? UnitPrice { get; set; }
    public bool PriceIncludesVat { get; set; }
    public decimal? VatRate { get; set; }
    public string? Currency { get; set; }
    public string? ValidUntil { get; set; }
    public bool? Accepted { get; set; }
    public string? Reason { get; set; }
    // iş emri
    public string? Depo { get; set; }
    public string? PlannedStart { get; set; }
    public string? PlannedEnd { get; set; }
    public List<ProdMaterialInput>? Materials { get; set; }
    // hareketler
    public string? StockCode { get; set; }
    public decimal? Qty { get; set; }
    public decimal? QtyOk { get; set; }
    public decimal? QtyNok { get; set; }
    public bool Final { get; set; }
    public bool InWolvox { get; set; }
    public string? PurchaseId { get; set; }
    public string? SupplierCode { get; set; }
    public string? Packages { get; set; }
    public string? Carrier { get; set; }
    public string? CollectionClientId { get; set; }
    public bool AcknowledgePartial { get; set; }
}

/// <summary>
/// Üretim modülü (kullanıcı isteği 2026-11-05): müşteri talebi → teknik inceleme → maliyet → teklif → sipariş + iş emri → malzeme / satın alma / kabul → üretim →
/// kalite → sevkiyat onayı → sevkiyat → fatura / tahsilat → kapanış. Mevcut teklif / sipariş (<see cref="DocumentService"/>), fatura sihirbazı ve Tahsilat modülü yeniden kullanılır.
/// WOLVOX'a HİÇBİR ŞEY YAZILMAZ: stok hareketleri üretim defterinde (iş emrine bağlı) tutulur, WOLVOX bakiyesi yalnızca okunur.
/// Yetkili kullanıcılar (sevkiyat onayı, işi kapatma): <c>PRODUCTION_ADMINS</c> (.env, virgülle ayrılmış kullanıcı adları; şirket başına COMPANY_&lt;kod&gt;_ ile verilebilir).
/// </summary>
public partial class ProductionService(SubmissionStore store, WolvoxReadOnlyDb db, WolvoxDirectory directory, DocumentService documents, WebUserStore users,
    IReadOnlyDictionary<string, string> env)
{
    public const decimal MaxQty = 1_000_000_000m;
    private readonly StockCountReader _reader = new(db);

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();

    [GeneratedRegex("^[A-Za-z0-9-]{16,64}$")]
    private static partial Regex ClientIdPattern();

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };
    private static InvoiceResponse From(ProdResult r) => Fail(r.Code ?? "ERROR", r.Message ?? "İşlem yapılamadı.");

    // ---------- yetki ----------

    /// <summary>Kullanıcı adı: geçit önekini (php:) atar.</summary>
    private static string RawUser(string user) => user.StartsWith("php:", StringComparison.Ordinal) ? user[4..] : user;

    public bool IsAuthorized(string user)
    {
        var list = (env.GetValueOrDefault("PRODUCTION_ADMINS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return list.Any(a => string.Equals(a, RawUser(user), StringComparison.OrdinalIgnoreCase));
    }

    private InvoiceResponse? RequireAuthorized(string user, string action) =>
        IsAuthorized(user) ? null : Fail("NOT_AUTHORIZED", $"{action} yetkili kullanıcı gerektirir (PRODUCTION_ADMINS). Yöneticinize başvurun.");

    // ---------- doğrulama yardımcıları ----------

    private static bool GoodQty(decimal? q, bool allowZero = false) => q is { } v && (allowZero ? v >= 0 : v > 0) && v <= MaxQty && decimal.Round(v, 4) == v;
    private static string? Clip(string? s, int max) { var t = Regex.Replace(s ?? "", @"\s+", " ").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static bool TryDate(string? s, out DateOnly? d)
    {
        d = null;
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (!DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var v)) return false;
        d = v; return true;
    }
    private bool BadClient(ProdInput i) => i.ClientId is null || !ClientIdPattern().IsMatch(i.ClientId);

    // ---------- DTO'lar ----------

    private static string EffectiveStatus(ProdRequest r, DocumentRecord? quote)
    {
        if (r.Status == ProdRequestStatus.Quoted && quote is not null)
        {
            if (quote.Status == DocumentStatus.Rejected) return ProdRequestStatus.Rejected;
            if (quote.Status is DocumentStatus.Accepted or DocumentStatus.Ordered or DocumentStatus.Invoiced) return ProdRequestStatus.Accepted;
        }
        return r.Status;
    }

    private object RequestSummary(ProdRequest r)
    {
        var quote = r.QuoteId is null ? null : store.GetDocument(r.QuoteId);
        return new
        {
            r.Id, r.No, r.CustomerCode, r.CustomerName, r.ProductCode, r.ProductName, r.Quantity, r.Unit, Status = EffectiveStatus(r, quote), r.EstCost, r.QuoteId,
            QuoteNo = quote?.No, QuoteStatus = quote?.Status, r.WorkOrderId, r.CreatedBy, r.CreatedAt, r.UpdatedAt,
        };
    }

    private object WorkOrderSummary(ProdWorkOrder w)
    {
        var t = store.ProdTotalsOf(w.Id);
        return new { w.Id, w.No, w.CustomerCode, w.CustomerName, w.ProductCode, w.ProductName, w.Quantity, w.Unit, w.Status, w.Produced, w.PlannedStart, w.PlannedEnd, Shipped = t.Shipped, w.CreatedAt, w.UpdatedAt };
    }

    public object ListRequests(string? status, string? q)
    {
        var items = store.ListProdRequests(q?.Trim()).Select(r => (R: r, Quote: r.QuoteId is null ? null : store.GetDocument(r.QuoteId)))
            .Where(x => string.IsNullOrEmpty(status) || EffectiveStatus(x.R, x.Quote) == status.Trim().ToUpperInvariant())
            .Select(x => RequestSummary(x.R)).ToList();
        return new { Items = items };
    }

    public object ListWorkOrders(string? status, string? q) =>
        new { Items = store.ListProdWorkOrders(q?.Trim()).Where(w => string.IsNullOrEmpty(status) || w.Status == status.Trim().ToUpperInvariant()).Select(WorkOrderSummary).ToList() };

    // ---------- talepler ----------

    public object GetRequest(string id, string user)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        var r = store.GetProdRequest(id!);
        if (r is null) return Fail("NOT_FOUND", "Talep bulunamadı.");
        var quote = r.QuoteId is null ? null : store.GetDocument(r.QuoteId);
        // Teklif Teklifler sayfasında karara bağlandıysa talep durumu eşitlenir (idempotent)
        if (r.Status == ProdRequestStatus.Quoted && quote is not null)
        {
            if (quote.Status == DocumentStatus.Rejected) store.DecideProdQuote(r.Id, false, "Teklif reddedildi (Teklifler sayfası).", user);
            else if (quote.Status is DocumentStatus.Accepted or DocumentStatus.Ordered or DocumentStatus.Invoiced) store.DecideProdQuote(r.Id, true, null, user);
            r = store.GetProdRequest(id!)!;
        }
        var wo = r.WorkOrderId is null ? null : store.GetProdWorkOrder(r.WorkOrderId);
        var status = r.Status;
        var (next, blockers) = RequestNext(r, quote);
        return new
        {
            Item = r, Status = status, StatusLabel = status, NextAction = next, Blockers = blockers,
            Quote = quote is null ? null : new { quote.Id, quote.No, quote.Status, quote.PriceCurrency, quote.TotalExcl, quote.TotalGross, quote.ValidUntil, quote.Lines },
            WorkOrder = wo is null ? null : new { wo.Id, wo.No, wo.Status },
            Margin = quote is not null && r.EstCost is { } cost && quote.PriceCurrency == "TRY" ? (decimal?)(quote.TotalExcl - cost) : null,
            History = store.ListProdHistory("REQUEST", r.Id).Select(h => new { h.Action, h.From, h.To, h.By, h.At, h.Reason }).ToList(),
            Authorized = IsAuthorized(user),
        };
    }

    private static (string? Next, List<string> Blockers) RequestNext(ProdRequest r, DocumentRecord? quote)
    {
        var b = new List<string>();
        switch (r.Status)
        {
            case ProdRequestStatus.New: return ("Teknik incelemeyi kaydedin.", b);
            case ProdRequestStatus.Reviewed: return ("Tahmini maliyeti girin.", b);
            case ProdRequestStatus.NotFeasible: b.Add("Teknik inceleme: uygun değil" + (string.IsNullOrWhiteSpace(r.ReviewNote) ? "." : " — " + r.ReviewNote)); return (null, b);
            case ProdRequestStatus.Costed: return ("Teklifi hazırlayın (teklif fiyatı maliyetten ayrıdır).", b);
            case ProdRequestStatus.Quoted:
                if (quote?.Status == DocumentStatus.Rejected) { b.Add("Teklif reddedildi: sipariş ve iş emri açılamaz."); return (null, b); }
                return ("Teklif kararını kaydedin (kabul / ret).", b);
            case ProdRequestStatus.Accepted: return ("Sipariş ve iş emrini açın.", b);
            case ProdRequestStatus.Rejected: b.Add("Teklif reddedildi" + (string.IsNullOrWhiteSpace(r.RejectReason) ? "." : " — " + r.RejectReason) + " Sipariş ve iş emri açılamaz."); return (null, b);
            case ProdRequestStatus.InWork: return ("İş emrinden devam edin.", b);
            default: return (null, b);
        }
    }

    /// <summary>Talep oluşturur / günceller. Müşteri WOLVOX'ta aktif cari, ürün (varsa) aktif stok kartı olmalı.</summary>
    public async Task<object> SaveRequestAsync(ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (i.Id is null || !IdPattern().IsMatch(i.Id)) return Fail("VALIDATION_ERROR", "Talep kimliği gerekli (32 hex).");
        var errors = new List<string>();
        var customer = string.IsNullOrWhiteSpace(i.CustomerCode) ? null : await directory.CustomerByCodeAsync(i.CustomerCode, ct);
        if (string.IsNullOrWhiteSpace(i.CustomerCode)) errors.Add("Müşteri (cari) seçilmedi.");
        else if (customer is null) return Fail("CUSTOMER_NOT_FOUND", $"Cari WOLVOX'ta bulunamadı ya da pasif: {i.CustomerCode.Trim()}");
        string? productCode = null, productName = Clip(i.ProductName, 250), unit = Clip(i.Unit, 20);
        if (!string.IsNullOrWhiteSpace(i.ProductCode))
        {
            var stock = await directory.StockByCodeAsync(i.ProductCode, ct);
            if (stock is null) return Fail("STOCK_NOT_FOUND", $"Ürün WOLVOX'ta bulunamadı ya da pasif: {i.ProductCode.Trim()}");
            productCode = stock.Code; productName ??= stock.Name; unit ??= stock.Unit;
        }
        if (productName is null) errors.Add("Ürün adı gerekli.");
        if (!GoodQty(i.Quantity)) errors.Add("Miktar 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());
        var r = store.SaveProdRequest(i.Id, customer!.Code, customer.Name, productCode, productName!, i.Quantity!.Value, unit, Clip(i.Description, 1000), user);
        if (r is null) return Fail("NOT_EDITABLE", "Bu talep artık düzenlenemez (teklife bağlanmış ya da sonlanmış).");
        users.Audit(user, "prod_request_save", "OK", r.No, ip, $"{customer.Code} {productCode}");
        return new { Item = r };
    }

    public object Review(string id, ProdInput i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        if (i.Feasible is null) return Fail("VALIDATION_ERROR", "Sonuç (uygun / uygun değil) gerekli.");
        var note = Clip(i.Note, 1000);
        if (note is null) return Fail("VALIDATION_ERROR", "Teknik inceleme notu gerekli.");
        var res = store.ReviewProdRequest(id!, i.Feasible.Value, note, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_request_review", i.Feasible.Value ? "FEASIBLE" : "NOT_FEASIBLE", id, ip);
        return GetRequest(id!, user);
    }

    public object Cost(string id, ProdInput i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        if (!GoodQty(i.EstimatedCost, allowZero: true)) return Fail("VALIDATION_ERROR", "Tahmini maliyet 0 ya da daha büyük (en çok 4 ondalık) olmalı.");
        var res = store.CostProdRequest(id!, i.EstimatedCost!.Value, Clip(i.Note, 1000), user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_request_cost", "OK", id, ip);
        return GetRequest(id!, user);
    }

    /// <summary>Teklifi hazırlar: mevcut teklif belgesi (Teklifler) talep kimliğiyle oluşturulur; fiyat maliyetten AYRIDIR. Ürün stok kartı gerekir.</summary>
    public async Task<object> PrepareQuoteAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        var r = store.GetProdRequest(id!);
        if (r is null) return Fail("NOT_FOUND", "Talep bulunamadı.");
        if (r.Status == ProdRequestStatus.Quoted && r.QuoteId is not null) return GetRequest(id!, user);   // tekrar çağrı: aynı teklif
        if (r.Status != ProdRequestStatus.Costed) return Fail("NOT_ALLOWED", "Teklif yalnızca teknik incelemesi uygun, maliyeti girilmiş talepte hazırlanır.");
        if (r.ProductCode is null) return Fail("PRODUCT_REQUIRED", "Teklif için talebe mevcut bir stok kartı (ürün) bağlanmalı: talebi düzenleyip ürün kodunu seçin.");
        if (!GoodQty(i.UnitPrice, allowZero: true)) return Fail("VALIDATION_ERROR", "Birim fiyat 0 ya da daha büyük (en çok 4 ondalık) olmalı.");
        var currency = i.Currency?.Trim().ToUpperInvariant() == "USD" ? "USD" : "TRY";
        var res = await documents.SaveAsync(new DocumentInputDto
        {
            Id = r.Id, Type = "quote", CustomerCode = r.CustomerCode, Date = DateTime.Today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), ValidUntil = i.ValidUntil,
            PriceCurrency = currency, Note = $"Üretim talebi {r.No}",
            Lines = [new DocumentLineDto { StockCode = r.ProductCode, Description = r.ProductName, Quantity = r.Quantity, Price = i.UnitPrice, PriceIncludesVat = i.PriceIncludesVat, VatRate = i.VatRate ?? 20m }],
        }, user, ip, ct);
        if (res is InvoiceResponse err) return err;
        var attach = store.AttachProdQuote(r.Id, r.Id, user);
        if (!attach.Ok) return From(attach);
        users.Audit(user, "prod_request_quote", "OK", r.No, ip);
        return GetRequest(id!, user);
    }

    /// <summary>Teklif kararı (kabul / ret). Reddedilen tekliften sipariş ve iş emri açılamaz (hem burada hem Teklifler → "Siparişe çevir"de engellenir).</summary>
    public object DecideQuote(string id, ProdInput i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        if (i.Accepted is null) return Fail("VALIDATION_ERROR", "Karar (kabul / ret) gerekli.");
        var r = store.GetProdRequest(id!);
        if (r is null) return Fail("NOT_FOUND", "Talep bulunamadı.");
        if (r.QuoteId is null) return Fail("NOT_ALLOWED", "Önce teklif hazırlanmalı.");
        var reason = Clip(i.Reason, 500);
        if (i.Accepted == false && reason is null) return Fail("VALIDATION_ERROR", "Ret gerekçesi gerekli.");
        var q = store.GetDocument(r.QuoteId);
        if (q is null) return Fail("NOT_FOUND", "Teklif belgesi bulunamadı.");
        if (i.Accepted == true && q.Status != DocumentStatus.Accepted)
        {
            var st = documents.SetStatus(q.Id, new DocumentStatusDto { Status = "ACCEPTED" }, user, ip);
            if (st is InvoiceResponse e) return e;
        }
        else if (i.Accepted == false && q.Status != DocumentStatus.Rejected)
        {
            var st = documents.SetStatus(q.Id, new DocumentStatusDto { Status = "REJECTED" }, user, ip);
            if (st is InvoiceResponse e) return e;
        }
        var res = store.DecideProdQuote(r.Id, i.Accepted == true, reason, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_quote_decision", i.Accepted == true ? "ACCEPTED" : "REJECTED", r.No, ip, reason);
        return GetRequest(id!, user);
    }

    public object CancelRequest(string id, ProdInput i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        var reason = Clip(i.Reason, 500);
        if (reason is null) return Fail("VALIDATION_ERROR", "İptal gerekçesi gerekli.");
        // Teklifler sayfasından siparişe çevrilmiş (iptal edilmemiş) siparişi olan talep iptal edilmez: ortada sahipsiz sipariş kalmasın
        if (store.GetProdRequest(id!)?.QuoteId is { } quoteId && store.GetDocument(quoteId)?.ToId is { } toId && store.GetDocument(toId) is { Status: not DocumentStatus.Cancelled } order)
            return Fail("NOT_ALLOWED", $"Teklif siparişe çevrilmiş ({order.No}); önce siparişi iptal edin ya da iş emrini açın.");
        var res = store.CancelProdRequest(id!, reason, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_request_cancel", "OK", id, ip, reason);
        return GetRequest(id!, user);
    }

    /// <summary>
    /// Kabul edilen tekliften müşteri siparişini (mevcut <see cref="DocumentService.ToOrder"/>) ve iş emrini açar. Tekrar çağrı aynı sipariş ve iş emrini döner (çoğaltmaz):
    /// iş emri talep ve teklif başına tektir (UNIQUE). Reddedilen / kararsız teklifte açılmaz.
    /// </summary>
    public object StartOrder(string id, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz talep kimliği.");
        lock (StartLock)   // aynı talep için eşzamanlı çift tıklama: sipariş + iş emri tek akışta
        {
            var existing = store.GetProdWorkOrderByRequest(id!);
            if (existing is not null) return new { Item = existing, Replayed = true };
            var r = store.GetProdRequest(id!);
            if (r is null) return Fail("NOT_FOUND", "Talep bulunamadı.");
            if (r.QuoteId is null) return Fail("NOT_ALLOWED", "Teklif hazırlanmamış.");
            var q = store.GetDocument(r.QuoteId);
            if (q is null) return Fail("NOT_FOUND", "Teklif belgesi bulunamadı.");
            if (q.Status == DocumentStatus.Rejected) return Fail("QUOTE_REJECTED", "Teklif reddedildi: sipariş ve iş emri açılamaz.");
            if (q.Status is not (DocumentStatus.Accepted or DocumentStatus.Ordered)) return Fail("QUOTE_NOT_ACCEPTED", "Teklif kabul edilmeden sipariş ve iş emri açılamaz.");
            // Teklif Teklifler sayfasından da düzenlenebilir: ürün / miktar, teknik inceleme ve maliyetin yapıldığı talepten sapmışsa iş emri açılmaz (fiyat / KDV değişebilir)
            if (q.Lines.Count != 1 || !string.Equals(q.Lines[0].StockCode, r.ProductCode, StringComparison.Ordinal) || q.Lines[0].Quantity != r.Quantity)
                return Fail("QUOTE_CHANGED", "Teklif satırı talepten farklı (ürün ya da miktar değişmiş). Teklifi talebe uygun düzeltin; sipariş ve iş emri açılmadı.");
            if (r.Status == ProdRequestStatus.Quoted) store.DecideProdQuote(r.Id, true, null, user);   // Teklifler sayfasında kabul edilmişse eşitle
            if (q.Status == DocumentStatus.Accepted)
            {
                var o = documents.ToOrder(q.Id, user, ip);
                if (o is InvoiceResponse e) return e;
                q = store.GetDocument(q.Id)!;
            }
            if (q.ToId is null) return Fail("ORDER_MISSING", "Sipariş belgesi bulunamadı (teklif siparişe bağlı değil).");
            var (wo, created, result) = store.CreateProdWorkOrder(r.Id, q.ToId, r.ProductCode ?? "", r.ProductName, r.Unit, user);
            if (!result.Ok) return From(result);
            if (created) users.Audit(user, "prod_workorder_create", "OK", wo!.No, ip, $"sipariş {q.ToId}");
            return new { Item = wo, Replayed = !created };
        }
    }

    private static readonly object StartLock = new();

    // ---------- iş emri: okuma modeli ----------

    /// <summary>WOLVOX depo adları (salt okunur). Testte geçersiz kılınır.</summary>
    protected virtual async Task<IReadOnlyList<string>> DepotNamesAsync(CancellationToken ct) => (await _reader.ReadDepotsAsync(ct)).Names;

    /// <summary>Stok kodu → WOLVOX bakiyesi (seçili depo ya da tüm depolar; salt okunur). Testte geçersiz kılınır.</summary>
    protected virtual async Task<Dictionary<string, decimal>> BalancesAsync(IEnumerable<string> stockCodes, string? depo, CancellationToken ct)
    {
        var codes = stockCodes.Distinct(StringComparer.Ordinal).ToList();
        var ids = new Dictionary<string, long>(StringComparer.Ordinal);
        foreach (var c in codes) if (await directory.StockByCodeAsync(c, ct) is { } s) ids[c] = s.Id;
        var result = codes.ToDictionary(c => c, _ => 0m, StringComparer.Ordinal);
        if (ids.Count == 0) return result;
        var movements = await _reader.ReadMovementsAsync(ids.Values, ct);
        var scope = string.IsNullOrWhiteSpace(depo) ? DepoScope.All : DepoScope.Only(depo!);
        foreach (var (code, sid) in ids) result[code] = StockCalculator.Balance(movements.Where(m => m.StockId == sid), DateTime.Now, scope);
        return result;
    }

    private async Task<List<ProdMaterialStatus>> MaterialStatusAsync(ProdWorkOrder wo, CancellationToken ct)
    {
        var mats = store.ListProdMaterials(wo.Id);
        var balances = await BalancesAsync(mats.Select(m => m.StockCode), wo.Depo, ct);
        var purchases = store.ListProdPurchases(wo.Id);
        var list = new List<ProdMaterialStatus>();
        foreach (var m in mats)
        {
            var remaining = Math.Max(m.Required - m.Consumed, 0m);
            var wb = balances.GetValueOrDefault(m.StockCode);
            var ledger = store.ProdLedgerNet(m.StockCode);
            var reserved = store.ProdReservedByOthers(m.StockCode, wo.Id);
            var available = wb + ledger - reserved;
            var onOrder = purchases.Where(p => p.StockCode == m.StockCode && p.Status == "OPEN").Sum(p => p.QtyOrdered - p.Received);
            var received = purchases.Where(p => p.StockCode == m.StockCode).Sum(p => p.Received);
            list.Add(new ProdMaterialStatus(m.StockCode, m.Name, m.Unit, m.Required, m.Consumed, remaining, wb, ledger, reserved, Math.Max(available, 0m),
                Math.Max(remaining - Math.Max(available, 0m), 0m), onOrder, received));
        }
        return list;
    }

    public async Task<object> GetWorkOrderAsync(string id, string user, CancellationToken ct)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var wo = store.GetProdWorkOrder(id!);
        if (wo is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var materials = await MaterialStatusAsync(wo, ct);
        var totals = store.ProdTotalsOf(wo.Id);
        var order = store.GetDocument(wo.OrderId);
        var invoiced = order?.Status == DocumentStatus.Invoiced;
        var currency = order?.PriceCurrency ?? "TRY";
        var links = store.ListProdCollectionLinks(wo.Id);
        var collections = links.Select(c => store.GetCollection(c)).Where(c => c is { DeletedAt: null }).Select(c => c!).ToList();
        var collected = currency == "USD" ? collections.Where(c => c.Symbol == "$").Sum(c => c.AmountFx ?? 0m) : collections.Sum(c => c.AmountTl);
        decimal? payable = invoiced && order is not null ? order.TotalGross : null;
        var close = ProductionStage.Close(wo, totals, invoiced, payable, collected);
        var quality = store.ListProdQuality(wo.Id);
        var stage = ProductionStage.Describe(wo, materials, totals, invoiced, close, quality.Count(q => q.Kind == "INTERMEDIATE" && q.QtyNok > 0));
        var candidates = store.ListCollections(500)
            .Where(c => c.Kind == "collection" && c.Status == CollectionStatus.Posted && c.DeletedAt is null && c.CustomerCode == wo.CustomerCode
                        && (store.ProdCollectionOwner(c.ClientId) is null))
            .Select(c => new { c.ClientId, c.AmountTl, c.AmountFx, c.Symbol, c.EntryDate, c.Description, c.EvrakNo }).ToList();
        var request = store.GetProdRequest(wo.RequestId);
        return new
        {
            Item = wo, Stage = stage,
            Materials = materials,
            Purchases = store.ListProdPurchases(wo.Id), Receipts = store.ListProdReceipts(wo.Id), Moves = store.ListProdMoves(wo.Id),
            Quality = quality,
            Totals = new { totals.Produced, totals.FinalOk, totals.FinalNok, totals.FinalChecks, totals.Approved, totals.Shipped,
                ToApprove = ProductionStage.ToApprove(wo, totals), ToShip = Math.Max(totals.Approved - totals.Shipped, 0m) },
            ShipApprovals = store.ListProdShipApprovals(wo.Id), Shipments = store.ListProdShipments(wo.Id),
            Order = order is null ? null : new { order.Id, order.No, order.Status, order.PriceCurrency, order.TotalGross, order.InvoiceNo, order.InvoiceExternalId, order.InvoicedAt },
            Request = request is null ? null : new { request.Id, request.No, request.QuoteId },
            Quote = store.GetDocument(wo.QuoteId) is { } qd ? new { qd.Id, qd.No, qd.Status, qd.TotalGross, qd.PriceCurrency } : null,
            Payment = new { close.PaymentStatus, close.Payable, Collected = collected, Currency = currency, Linked = collections.Select(c => new { c.ClientId, c.AmountTl, c.AmountFx, c.Symbol, c.EntryDate, c.Description, c.EvrakNo }).ToList(), Candidates = candidates },
            Close = new { close.Allowed, close.NeedsPartialAck, close.Blockers },
            History = store.ListProdHistory("WORK_ORDER", wo.Id).Select(h => new { h.Action, h.From, h.To, h.By, h.At, h.Reason }).ToList(),
            Authorized = IsAuthorized(user),
        };
    }

    // ---------- iş emri: eylemler ----------

    private bool Valid(string? id) => id is not null && IdPattern().IsMatch(id);

    public async Task<object> PlanAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var errors = new List<string>();
        string? depo = null;
        if (!string.IsNullOrWhiteSpace(i.Depo))
        {
            var depots = await DepotNamesAsync(ct);
            depo = depots.FirstOrDefault(n => string.Equals(n, i.Depo.Trim(), StringComparison.OrdinalIgnoreCase));
            if (depo is null) errors.Add($"Depo bulunamadı: {i.Depo.Trim()}");
        }
        if (!TryDate(i.PlannedStart, out var start)) errors.Add("Planlanan başlangıç yyyy-MM-dd biçiminde olmalı.");
        if (!TryDate(i.PlannedEnd, out var end)) errors.Add("Planlanan bitiş yyyy-MM-dd biçiminde olmalı.");
        if (start is { } s && end is { } e && e < s) errors.Add("Planlanan bitiş, başlangıçtan önce olamaz.");
        var mats = new List<ProdMaterial>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var m in i.Materials ?? [])
        {
            if (string.IsNullOrWhiteSpace(m.StockCode)) { errors.Add("Malzeme stok kodu boş olamaz."); continue; }
            var stock = await directory.StockByCodeAsync(m.StockCode, ct);
            if (stock is null) { errors.Add($"Malzeme WOLVOX'ta bulunamadı ya da pasif: {m.StockCode.Trim()}"); continue; }
            if (!seen.Add(stock.Code)) { errors.Add($"Malzeme birden fazla girilmiş: {stock.Code}"); continue; }
            if (!GoodQty(m.Required)) { errors.Add($"{stock.Code}: gereken miktar 0'dan büyük (en çok 4 ondalık) olmalı."); continue; }
            mats.Add(new ProdMaterial(stock.Code, stock.Name, stock.Unit, m.Required!.Value, 0m));
        }
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());
        var res = store.PlanProdWorkOrder(id, depo, start, end, Clip(i.Note, 1000), mats, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_workorder_plan", "OK", id, ip, $"{mats.Count} malzeme");
        return await GetWorkOrderAsync(id, user, ct);
    }

    /// <summary>Üretime geç: stok SUNUCUDA yeniden doğrulanır (WOLVOX bakiyesi + üretim defteri − diğer üretimlerin rezervi). Eksik varsa geçilmez ve eksikler listelenir.</summary>
    public async Task<object> StartAsync(string id, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var wo = store.GetProdWorkOrder(id);
        if (wo is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var balances = await BalancesAsync(store.ListProdMaterials(id).Select(m => m.StockCode), wo.Depo, ct);
        var (res, shortages) = store.StartProdWorkOrder(id, balances, user);
        if (!res.Ok)
        {
            if (res.Code == "SHORTAGE")
                return new InvoiceResponse { ErrorCode = "SHORTAGE", Errors = shortages.Select(s => $"{s.Name} ({s.StockCode}): eksik {ProductionStage.Fmt(s.Missing)} (gereken {ProductionStage.Fmt(s.Remaining)}, kullanılabilir {ProductionStage.Fmt(s.Available)})").Prepend(res.Message!).ToList() };
            return From(res);
        }
        users.Audit(user, "prod_workorder_start", "OK", id, ip);
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> AddPurchaseAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        if (string.IsNullOrWhiteSpace(i.StockCode)) return Fail("VALIDATION_ERROR", "Stok kodu gerekli.");
        if (!GoodQty(i.Qty)) return Fail("VALIDATION_ERROR", "Miktar 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var stock = await directory.StockByCodeAsync(i.StockCode, ct);
        if (stock is null) return Fail("STOCK_NOT_FOUND", $"Stok bulunamadı: {i.StockCode.Trim()}");
        string? supName = null, supCode = null;
        if (!string.IsNullOrWhiteSpace(i.SupplierCode))
        {
            var sup = await directory.CustomerByCodeAsync(i.SupplierCode, ct);
            if (sup is null) return Fail("CUSTOMER_NOT_FOUND", $"Tedarikçi cari bulunamadı: {i.SupplierCode.Trim()}");
            supCode = sup.Code; supName = sup.Name;
        }
        var res = store.AddProdPurchase(id, stock.Code, stock.Name, stock.Unit, i.Qty!.Value, supCode, supName, Clip(i.Note, 500), user, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("purchase:" + i.ClientId))).ToLowerInvariant()[..32]);   // istemci kimliğinden türetilen 32 hex: tekrar gönderim ikinci kayıt açmaz
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_purchase", "OK", id, ip, $"{stock.Code} × {i.Qty}");
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> AddReceiptAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        if (!Valid(i.PurchaseId)) return Fail("VALIDATION_ERROR", "Satın alma kaydı seçilmedi.");
        if (!GoodQty(i.Qty)) return Fail("VALIDATION_ERROR", "Kabul miktarı 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var purchase = store.ListProdPurchases(id).FirstOrDefault(p => p.Id == i.PurchaseId);
        if (purchase is null) return Fail("NOT_FOUND", "Satın alma kaydı bu iş emrine ait değil.");
        var res = store.AddProdReceipt(purchase.Id, i.Qty!.Value, i.InWolvox, Clip(i.Note, 500), i.ClientId!, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_receipt", res.Replayed ? "REPLAY" : "OK", id, ip, $"{purchase.StockCode} × {i.Qty}");
        return await GetWorkOrderAsync(id, user, ct);   // her kabulden sonra eksikler yeniden hesaplanır
    }

    public async Task<object> ConsumeAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        if (string.IsNullOrWhiteSpace(i.StockCode)) return Fail("VALIDATION_ERROR", "Stok kodu gerekli.");
        if (!GoodQty(i.Qty)) return Fail("VALIDATION_ERROR", "Tüketim 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var wo = store.GetProdWorkOrder(id);
        if (wo is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var code = i.StockCode.Trim();
        var balance = (await BalancesAsync([code], wo.Depo, ct)).GetValueOrDefault(code);   // stok hareketi yazılırken bakiye yeniden doğrulanır
        var res = store.RecordProdConsumption(id, code, i.Qty!.Value, balance, Clip(i.Note, 500), i.ClientId!, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_consumption", res.Replayed ? "REPLAY" : "OK", id, ip, $"{code} × {i.Qty}");
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> OutputAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        if (!GoodQty(i.Qty)) return Fail("VALIDATION_ERROR", "Üretilen miktar 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var res = store.RecordProdOutput(id, i.Qty!.Value, Clip(i.Note, 500), i.ClientId!, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_output", res.Replayed ? "REPLAY" : "OK", id, ip, $"{i.Qty}");
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> CompleteAsync(string id, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var res = store.CompleteProdWorkOrder(id, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_complete", "OK", id, ip);
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> QualityAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var ok = i.QtyOk ?? 0m; var nok = i.QtyNok ?? 0m;
        if (!GoodQty(ok, allowZero: true) || !GoodQty(nok, allowZero: true) || ok + nok <= 0) return Fail("VALIDATION_ERROR", "Uygun ve uygunsuz miktar 0 ya da daha büyük olmalı; en az biri 0'dan büyük olmalı.");
        var note = Clip(i.Note, 1000);
        if (nok > 0 && note is null) return Fail("VALIDATION_ERROR", "Uygunsuzluk kaydında neden / açıklama gerekli.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var res = store.AddProdQuality(id, i.Final, ok, nok, note, i.ClientId!, user);
        if (!res.Ok) return From(res);
        users.Audit(user, i.Final ? "prod_quality_final" : "prod_quality_intermediate", nok > 0 ? "NOK" : "OK", id, ip, $"uygun {ok}, uygunsuz {nok}");
        return await GetWorkOrderAsync(id, user, ct);
    }

    /// <summary>Sevkiyat onayı: YETKİLİ kullanıcı. Onay, final kalite kontrolünde uygun bulunan miktarı aşamaz; uygunsuz miktar sevkiyata kapalıdır.</summary>
    public async Task<object> ApproveShipmentAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (RequireAuthorized(user, "Sevkiyat onayı") is { } denied) { users.Audit(user, "prod_ship_approval", "DENIED", id, ip); return denied; }
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        if (!GoodQty(i.Qty)) return Fail("VALIDATION_ERROR", "Onaylanan miktar 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var res = store.AddProdShipApproval(id, i.Qty!.Value, Clip(i.Note, 500), i.ClientId!, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_ship_approval", res.Replayed ? "REPLAY" : "OK", id, ip, $"{i.Qty}");
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> ShipAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        if (!GoodQty(i.Qty)) return Fail("VALIDATION_ERROR", "Sevk miktarı 0'dan büyük (en çok 4 ondalık) olmalı.");
        if (BadClient(i)) return Fail("VALIDATION_ERROR", "İstemci kimliği gerekli (16-64 karakter).");
        var res = store.AddProdShipment(id, i.Qty!.Value, Clip(i.Packages, 200), Clip(i.Carrier, 200), Clip(i.Note, 500), i.ClientId!, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_shipment", res.Replayed ? "REPLAY" : "OK", id, ip, $"{i.Qty}");
        return await GetWorkOrderAsync(id, user, ct);
    }

    /// <summary>Tahsilatı (Tahsilat modülünde işlenmiş kayıt) iş emrine bağlar: aynı cari, işlenmiş, silinmemiş tahsilat; kayıt başına tek bağlantı. Tahsilat BURADAN oluşturulmaz (mükerrer kayıt yok).</summary>
    public async Task<object> LinkCollectionAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var wo = store.GetProdWorkOrder(id);
        if (wo is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        if (i.CollectionClientId is null || store.GetCollection(i.CollectionClientId) is not { } c) return Fail("NOT_FOUND", "Tahsilat kaydı bulunamadı.");
        if (c.Kind != "collection" || c.Status != CollectionStatus.Posted || c.DeletedAt is not null) return Fail("NOT_ALLOWED", "Yalnızca WOLVOX'a işlenmiş, silinmemiş tahsilat bağlanabilir.");
        if (c.CustomerCode != wo.CustomerCode) return Fail("NOT_ALLOWED", "Tahsilat bu iş emrinin müşterisine ait değil.");
        var res = store.LinkProdCollection(id, c.ClientId, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_collection_link", res.Replayed ? "REPLAY" : "OK", id, ip, c.EvrakNo);
        return await GetWorkOrderAsync(id, user, ct);
    }

    /// <summary>
    /// İşi kapatır: YETKİLİ kullanıcının açık işlemi. Fatura ve tahsilat durumu önce gösterilir. Tahsilat tam değilse (kısmi / yok / karşılaştırılamayan döviz)
    /// <see cref="ProdInput.AcknowledgePartial"/> ve gerekçe zorunludur (tam tahsilat şartı açık karar olarak raporlanır).
    /// </summary>
    public async Task<object> CloseAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (RequireAuthorized(user, "İşi kapatma") is { } denied) { users.Audit(user, "prod_close", "DENIED", id, ip); return denied; }
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var wo = store.GetProdWorkOrder(id);
        if (wo is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        if (wo.Status == ProdWoStatus.Closed) return await GetWorkOrderAsync(id, user, ct);   // tekrar çağrı: değişmez
        var order = store.GetDocument(wo.OrderId);
        var invoiced = order?.Status == DocumentStatus.Invoiced;
        var links = store.ListProdCollectionLinks(id).Select(c => store.GetCollection(c)).Where(c => c is { DeletedAt: null }).Select(c => c!).ToList();
        var collected = (order?.PriceCurrency ?? "TRY") == "USD" ? links.Where(c => c.Symbol == "$").Sum(c => c.AmountFx ?? 0m) : links.Sum(c => c.AmountTl);
        var close = ProductionStage.Close(wo, store.ProdTotalsOf(id), invoiced, invoiced ? order!.TotalGross : null, collected);
        if (!close.Allowed) return Fail("NOT_ALLOWED", close.Blockers.ToArray());
        var reason = Clip(i.Reason, 500);
        if (close.NeedsPartialAck && (!i.AcknowledgePartial || reason is null))
            return Fail("PARTIAL_PAYMENT_ACK_REQUIRED", $"Tahsilat tamamlanmadı ({close.PaymentStatus}; tahsil edilen {ProductionStage.Fmt(collected)}, fatura {(close.Payable is null ? "—" : ProductionStage.Fmt(close.Payable.Value))}). Kapatmak için onay kutusunu işaretleyin ve gerekçe yazın.");
        var res = store.CloseProdWorkOrder(id, close.NeedsPartialAck ? $"Tahsilat tamamlanmadan kapatıldı ({close.PaymentStatus}): {reason}" : reason, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_close", close.NeedsPartialAck ? "CLOSED_PARTIAL" : "CLOSED", id, ip, reason);
        return await GetWorkOrderAsync(id, user, ct);
    }

    public async Task<object> CancelWorkOrderAsync(string id, ProdInput i, string user, string? ip, CancellationToken ct)
    {
        if (!Valid(id)) return Fail("VALIDATION_ERROR", "Geçersiz iş emri kimliği.");
        var reason = Clip(i.Reason, 500);
        if (reason is null) return Fail("VALIDATION_ERROR", "İptal gerekçesi gerekli.");
        var res = store.CancelProdWorkOrder(id, reason, user);
        if (!res.Ok) return From(res);
        users.Audit(user, "prod_workorder_cancel", "OK", id, ip, reason);
        return await GetWorkOrderAsync(id, user, ct);
    }


    // ---------- tek giriş noktası (uçlar eylem adıyla çağırır) ----------

    public async Task<object> DispatchRequestAsync(string? id, string action, ProdInput i, string user, string? ip, CancellationToken ct) => action switch
    {
        "save" => await SaveRequestAsync(i, user, ip, ct),
        "review" => Review(id ?? "", i, user, ip),
        "cost" => Cost(id ?? "", i, user, ip),
        "quote" => await PrepareQuoteAsync(id ?? "", i, user, ip, ct),
        "decision" => DecideQuote(id ?? "", i, user, ip),
        "start-order" => StartOrder(id ?? "", user, ip),
        "cancel" => CancelRequest(id ?? "", i, user, ip),
        _ => Fail("NOT_FOUND", "Bilinmeyen eylem."),
    };

    public async Task<object> DispatchWorkOrderAsync(string id, string action, ProdInput i, string user, string? ip, CancellationToken ct) => action switch
    {
        "plan" => await PlanAsync(id, i, user, ip, ct),
        "start" => await StartAsync(id, user, ip, ct),
        "purchase" => await AddPurchaseAsync(id, i, user, ip, ct),
        "receipt" => await AddReceiptAsync(id, i, user, ip, ct),
        "consume" => await ConsumeAsync(id, i, user, ip, ct),
        "output" => await OutputAsync(id, i, user, ip, ct),
        "complete" => await CompleteAsync(id, user, ip, ct),
        "quality" => await QualityAsync(id, i, user, ip, ct),
        "approve-shipment" => await ApproveShipmentAsync(id, i, user, ip, ct),
        "ship" => await ShipAsync(id, i, user, ip, ct),
        "link-collection" => await LinkCollectionAsync(id, i, user, ip, ct),
        "close" => await CloseAsync(id, i, user, ip, ct),
        "cancel" => await CancelWorkOrderAsync(id, i, user, ip, ct),
        _ => Fail("NOT_FOUND", "Bilinmeyen eylem."),
    };
}
