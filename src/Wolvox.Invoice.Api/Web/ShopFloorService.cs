using System.Globalization;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Api.Print;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Production;

namespace Wolvox.Invoice.Api.Web;

public sealed class ShopOpInput { public string? OpType { get; set; } public string? WorkCenterId { get; set; } public int? PlannedMinutes { get; set; } }

public sealed class ShopImportRowsInput
{
    public string? Sheet { get; set; }
    public string? FileName { get; set; }
    /// <summary>Ham hücre satırları (metin / sayı). Tarih hücreleri Excel seri sayısı ya da ISO metni olarak gelir.</summary>
    public List<List<System.Text.Json.JsonElement>>? Rows { get; set; }
    public bool IncludeWarnings { get; set; } = true;
}

/// <summary>Atölye modülü istek gövdesi (tüm eylemler için ortak; her eylem yalnızca ihtiyacı olan alanları okur).</summary>
public sealed class ShopInput
{
    public string? ClientId { get; set; }
    public string? ParentNo { get; set; }
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    public string? ProductCode { get; set; }
    public string? ProductName { get; set; }
    public string? Drawing { get; set; }
    public string? DrawingRev { get; set; }
    public string? SalesOrderNo { get; set; }
    public decimal? TargetQty { get; set; }
    public string? Unit { get; set; }
    public string? OrderDate { get; set; }
    public string? DueDate { get; set; }
    public string? Note { get; set; }
    public List<ShopOpInput>? Ops { get; set; }
    public int? Version { get; set; }
    public string? Reason { get; set; }
    // saha olayı / kabul
    public string? OpId { get; set; }
    public string? Kind { get; set; }
    public decimal? Good { get; set; }
    public decimal? Scrap { get; set; }
    public decimal? Rework { get; set; }
    public decimal? Qty { get; set; }
    // iş merkezi / operasyon tipi
    public string? Code { get; set; }
    public string? Name { get; set; }
    public bool? Active { get; set; }
}

/// <summary>
/// Atölye (iş emri · operasyon rotası · iş merkezi · barkodlu saha girişi · barkodlu PDF · Excel içe aktarma). Kolay Fatura'nın kendi deposunda çalışır (şirket başına),
/// WOLVOX'a ve ERP'ye HİÇBİR ŞEY yazmaz; cari adı serbest metindir (otomatik cari bağlama yok). Yetki: <c>PRODUCTION_ADMINS</c> (onay, bekletme, iptal, tamamlama, mamul kabulü,
/// iş merkezi / operasyon tipi, içe aktarma); saha olayları (başlat / duraklat / devam / rapor / tamamla) oturum açmış her kullanıcıya açıktır, kimlik + zaman damgası kaydedilir.
/// Fazla üretim üst sınırı: .env <c>SHOPFLOOR_OVER_PCT</c> (varsayılan 20, ilk operasyonda hedefe göre).
/// </summary>
public sealed partial class ShopFloorService(SubmissionStore store, WebUserStore users, IReadOnlyDictionary<string, string> env)
{
    [GeneratedRegex("^[A-Za-z0-9-]{16,64}$")] private static partial Regex ClientIdPattern();
    [GeneratedRegex(@"^(UE-\d{4}-\d{4})(?:/(\d{1,5}))?$")] private static partial Regex CodePattern();

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };
    private static InvoiceResponse From(ProdResult r) => Fail(r.Code ?? "ERROR", r.Message ?? "İşlem yapılamadı.");
    private static string RawUser(string u) => u.StartsWith("php:", StringComparison.Ordinal) ? u[4..] : u;

    public bool IsAuthorized(string user) =>
        (env.GetValueOrDefault("PRODUCTION_ADMINS") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Any(a => string.Equals(a, RawUser(user), StringComparison.OrdinalIgnoreCase));

    private InvoiceResponse? RequireAuthorized(string user, string action) =>
        IsAuthorized(user) ? null : Fail("NOT_AUTHORIZED", $"{action} yetkili kullanıcı gerektirir (PRODUCTION_ADMINS). Yöneticinize başvurun.");

    private decimal OverPct => decimal.TryParse(env.GetValueOrDefault("SHOPFLOOR_OVER_PCT"), NumberStyles.Number, CultureInfo.InvariantCulture, out var p) && p is >= 0 and <= 200 ? p : 20m;

    private static string? Clip(string? s, int max) { var t = Regex.Replace(s ?? "", @"\s+", " ").Trim(); return t.Length == 0 ? null : t.Length > max ? t[..max] : t; }
    private static bool TryDate(string? s, out DateOnly? d)
    {
        d = null;
        if (string.IsNullOrWhiteSpace(s)) return true;
        if (!DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var v)) return false;
        d = v; return true;
    }
    private static bool GoodQty(decimal? q) => q is { } v && v > 0 && v <= 1_000_000_000m && decimal.Round(v, 4) == v;

    // ---------- okuma ----------

    private static object Dto(SfOrder o, SfTotals t) => new
    {
        o.Id, o.No, o.ParentNo, o.CustomerCode, o.CustomerName, o.ProductCode, o.ProductName, o.Drawing, o.DrawingRev, o.SalesOrderNo, o.TargetQty, o.Unit,
        OrderDate = o.OrderDate?.ToString("yyyy-MM-dd"), DueDate = o.DueDate?.ToString("yyyy-MM-dd"), o.State, o.Note, Imported = o.LegacyKey != null, o.Version, o.CreatedBy, o.CreatedAt,
        Late = o.DueDate is { } d && d < DateOnly.FromDateTime(DateTime.Now) && o.State is SfOrderState.Approved or SfOrderState.InProgress or SfOrderState.OnHold,
        Totals = t,
    };

    public object List(string? state, string? q, int? limit, int? offset)
    {
        var items = store.SfListOrders(state, q, limit ?? 200, offset ?? 0);
        var all = store.SfListOrders(null, null, 500);
        return new
        {
            Items = items.Select(o => Dto(o, store.SfTotalsOf(o.Id))).ToList(),
            Counts = all.GroupBy(o => o.State).ToDictionary(g => g.Key, g => g.Count()),
            Late = all.Count(o => o.DueDate is { } d && d < DateOnly.FromDateTime(DateTime.Now) && o.State is SfOrderState.Approved or SfOrderState.InProgress or SfOrderState.OnHold),
        };
    }

    public object Get(string idOrNo, string user)
    {
        var o = store.SfFindOrder(idOrNo);
        if (o is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var ops = store.SfOps(o.Id);
        return new
        {
            Order = Dto(o, store.SfTotalsOf(o.Id)),
            Ops = ops.Select(p => new { p.Id, p.Seq, p.OpType, p.WorkCenterId, p.WorkCenterName, p.PlannedMinutes, p.State, p.Good, p.Scrap, p.Rework, Barcode = ShopOrderPrintTemplate.OpCode(o.No, p.Seq) }).ToList(),
            Events = store.SfEvents(o.Id, 100).Select(e => new { e.Id, e.Seq, e.Kind, e.Good, e.Scrap, e.Rework, e.Reason, e.By, e.At }).ToList(),
            History = store.SfHistory(o.Id).Select(h => new { h.Action, h.From, h.To, h.By, h.At, h.Reason }).ToList(),
            Barcode = o.No, CanManage = IsAuthorized(user),
        };
    }

    /// <summary>Barkod çözümleme ("UE-2026-0001" ya da "UE-2026-0001/20"): oturum + şirket sınırı içinde emir / operasyon; opak, kişisel veri taşımaz.</summary>
    public object Resolve(string? code, string user)
    {
        var m = CodePattern().Match((code ?? "").Trim().ToUpperInvariant());
        if (!m.Success) return Fail("INVALID_CODE", "Barkod tanınmadı.");
        var o = store.SfFindOrder(m.Groups[1].Value);
        if (o is null) return Fail("NOT_FOUND", "Bu barkoda ait iş emri bu şirkette yok.");
        var ops = store.SfOps(o.Id);
        string? opId = null;
        if (m.Groups[2].Success) opId = ops.FirstOrDefault(p => p.Seq == int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture))?.Id;
        if (m.Groups[2].Success && opId is null) return Fail("NOT_FOUND", "Operasyon bulunamadı.");
        return new { OrderNo = o.No, OrderId = o.Id, OpId = opId };
    }

    public object Setup(string user) => new
    {
        WorkCenters = store.SfWorkCenters(), OpTypes = store.SfOpTypes(), DefaultOpTypes = SubmissionStore.SfDefaultOpTypes, CanManage = IsAuthorized(user), OverPct,
        ProductionAdminsConfigured = !string.IsNullOrWhiteSpace(env.GetValueOrDefault("PRODUCTION_ADMINS")),
    };

    // ---------- yazma ----------

    public object Dispatch(string? id, string action, ShopInput i, string user, string? ip)
    {
        InvoiceResponse? denied;
        switch (action)
        {
            case "save": return Create(i, user, ip);
            case "route": return Route(id!, i, user, ip);
            case "approve" or "hold" or "resume" or "cancel" or "complete":
                if ((denied = RequireAuthorized(user, "Bu işlem")) is not null) return denied;
                return Transition(id!, action, i, user, ip);
            case "event": return Event(id!, i, user, ip);
            case "accept":
                if ((denied = RequireAuthorized(user, "Mamul kabulü")) is not null) return denied;
                return Accept(id!, i, user, ip);
            default: return Fail("UNKNOWN_ACTION", "Bilinmeyen işlem.");
        }
    }

    private (List<SfOpIn>? Ops, InvoiceResponse? Error) ParseOps(List<ShopOpInput>? input)
    {
        var known = store.SfOpTypes().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var centers = store.SfWorkCenters(onlyActive: true).Select(c => c.Id).ToHashSet();
        var ops = new List<SfOpIn>();
        foreach (var o in input ?? new())
        {
            var t = Clip(o.OpType, 60);
            if (t is null) return (null, Fail("VALIDATION_ERROR", "Operasyon adı gerekli."));
            if (known.Count > 0 && !known.Contains(t)) return (null, Fail("VALIDATION_ERROR", $"Tanımsız operasyon: {t} (önce operasyon tipi ekleyin)."));
            if (o.WorkCenterId is { Length: > 0 } w && !centers.Contains(w)) return (null, Fail("VALIDATION_ERROR", "İş merkezi bulunamadı ya da pasif."));
            if (o.PlannedMinutes is { } m && (m < 0 || m > 600_000)) return (null, Fail("VALIDATION_ERROR", "Plan süresi geçersiz."));
            ops.Add(new SfOpIn(known.FirstOrDefault(k => string.Equals(k, t, StringComparison.OrdinalIgnoreCase)) ?? t, string.IsNullOrEmpty(o.WorkCenterId) ? null : o.WorkCenterId, o.PlannedMinutes));
        }
        if (ops.Count > 40) return (null, Fail("VALIDATION_ERROR", "En çok 40 operasyon."));
        return (ops, null);
    }

    private object Create(ShopInput i, string user, string? ip)
    {
        var errors = new List<string>();
        if (i.ClientId is null || !ClientIdPattern().IsMatch(i.ClientId)) errors.Add("İstemci kimliği geçersiz.");
        var name = Clip(i.ProductName, 200);
        if (name is null) errors.Add("Ürün / iş tanımı gerekli.");
        if (!GoodQty(i.TargetQty)) errors.Add("Hedef miktar sıfırdan büyük olmalı (en çok 4 ondalık).");
        else if (IntegerUnit(i.Unit) && i.TargetQty!.Value != decimal.Truncate(i.TargetQty.Value)) errors.Add("Bu birimde miktar tam sayı olmalı.");
        if (!TryDate(i.OrderDate, out var od)) errors.Add("Sipariş tarihi geçersiz (yyyy-MM-dd).");
        if (!TryDate(i.DueDate, out var dd)) errors.Add("Termin geçersiz (yyyy-MM-dd).");
        if (od is { } a && dd is { } b && b < a) errors.Add("Termin sipariş tarihinden önce olamaz.");
        var (ops, opErr) = ParseOps(i.Ops);
        if (opErr is not null) return opErr;
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());
        var (r, id) = store.SfCreateOrder(i.ClientId!, new SfOrderIn(Clip(i.ParentNo, 40), Clip(i.CustomerCode, 30), Clip(i.CustomerName, 150), Clip(i.ProductCode, 40), name!, Clip(i.Drawing, 80), Clip(i.DrawingRev, 20),
            Clip(i.SalesOrderNo, 40), i.TargetQty!.Value, Clip(i.Unit, 10)?.ToUpperInvariant(), od, dd, Clip(i.Note, 1000), ops!), user);
        if (!r.Ok) return From(r);
        users.Audit(user, "shop_order_save", r.Replayed ? "REPLAYED" : "OK", id, ip);
        return new { Ok = true, r.Replayed, Id = id, No = store.SfGetOrder(id!)!.No };
    }

    private static bool IntegerUnit(string? u) => u is not null && u.Trim().ToUpperInvariant() is "ADET" or "AD" or "ADT" or "PCS" or "TAKIM" or "SET";

    private object Route(string id, ShopInput i, string user, string? ip)
    {
        var (ops, err) = ParseOps(i.Ops);
        if (err is not null) return err;
        if (i.Version is null) return Fail("VALIDATION_ERROR", "Sürüm bilgisi gerekli.");
        var o = store.SfFindOrder(id);
        if (o is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var r = store.SfReplaceOps(o.Id, ops!, i.Version.Value, user);
        if (!r.Ok) return From(r);
        users.Audit(user, "shop_order_route", "OK", o.No, ip, $"{ops!.Count} operasyon");
        return new { Ok = true };
    }

    private object Transition(string id, string action, ShopInput i, string user, string? ip)
    {
        var o = store.SfFindOrder(id);
        if (o is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var r = store.SfTransition(o.Id, action, Clip(i.Reason, 300), i.Version, user);
        if (!r.Ok) return From(r);
        users.Audit(user, "shop_order_" + action, "OK", o.No, ip, Clip(i.Reason, 100));
        return new { Ok = true };
    }

    private object Event(string id, ShopInput i, string user, string? ip)
    {
        if (i.ClientId is null || !ClientIdPattern().IsMatch(i.ClientId)) return Fail("VALIDATION_ERROR", "İstemci kimliği geçersiz.");
        var o = store.SfFindOrder(id);
        if (o is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        // operasyon kimliği başka emre ait olamaz (başka emrin operasyonuna yazma / enumeration)
        var op = store.SfOps(o.Id).FirstOrDefault(p => p.Id == i.OpId);
        if (op is null) return Fail("NOT_FOUND", "Operasyon bu iş emrine ait değil.");
        var kind = (i.Kind ?? "").Trim().ToUpperInvariant();
        var r = store.SfEvent(i.ClientId, op.Id, kind, i.Good ?? 0, i.Scrap ?? 0, i.Rework ?? 0, Clip(i.Reason, 200), OverPct, user);
        if (!r.Ok) return From(r);
        users.Audit(user, "shop_event_" + kind.ToLowerInvariant(), r.Replayed ? "REPLAYED" : "OK", o.No, ip, $"{op.OpType}");
        return new { Ok = true, r.Replayed };
    }

    private object Accept(string id, ShopInput i, string user, string? ip)
    {
        if (i.ClientId is null || !ClientIdPattern().IsMatch(i.ClientId)) return Fail("VALIDATION_ERROR", "İstemci kimliği geçersiz.");
        var o = store.SfFindOrder(id);
        if (o is null) return Fail("NOT_FOUND", "İş emri bulunamadı.");
        var r = store.SfAccept(i.ClientId, o.Id, i.Qty ?? 0m, Clip(i.Note, 200), user);
        if (!r.Ok) return From(r);
        users.Audit(user, "shop_accept", r.Replayed ? "REPLAYED" : "OK", o.No, ip, i.Qty?.ToString(CultureInfo.InvariantCulture));
        return new { Ok = true, r.Replayed };
    }

    // ---------- iş merkezi / operasyon tipi ----------

    public object SaveWorkCenter(ShopInput i, string user, string? ip)
    {
        if (RequireAuthorized(user, "İş merkezi tanımı") is { } d) return d;
        var code = Clip(i.Code, 20)?.ToUpperInvariant(); var name = Clip(i.Name, 80);
        if (code is null || !Regex.IsMatch(code, @"^[A-Z0-9._-]{1,20}$") || name is null) return Fail("VALIDATION_ERROR", "İş merkezi kodu (harf / rakam) ve adı gerekli.");
        var r = store.SfSaveWorkCenter(code, name, i.Active ?? true, user);
        users.Audit(user, "shop_work_center", "OK", code, ip);
        return r.Ok ? new { Ok = true } : From(r);
    }

    public object AddOpTypes(ShopInput i, bool defaults, string user, string? ip)
    {
        if (RequireAuthorized(user, "Operasyon tipi tanımı") is { } d) return d;
        var names = defaults ? SubmissionStore.SfDefaultOpTypes : new[] { Clip(i.Name, 60) ?? "" }.Where(x => x.Length > 0).ToArray();
        if (names.Length == 0) return Fail("VALIDATION_ERROR", "Operasyon adı gerekli.");
        var n = store.SfAddOpTypes(names, user);
        users.Audit(user, "shop_op_types", "OK", null, ip, $"{n} yeni");
        return new { Ok = true, Added = n };
    }

    // ---------- PDF ----------

    public (byte[]? Content, string FileName, InvoiceResponse? Error) Pdf(string idOrNo, string user, string? ip)
    {
        var o = store.SfFindOrder(idOrNo);
        if (o is null) return (null, "", Fail("NOT_FOUND", "İş emri bulunamadı."));
        var bytes = ShopOrderPrintTemplate.Render(new ShopOrderPrintTemplate.Model(env.GetValueOrDefault("COMPANY_NAME") ?? "Kolay Fatura", o, store.SfOps(o.Id), DateTimeOffset.Now, RawUser(user)));
        users.Audit(user, "shop_order_pdf", "OK", o.No, ip);
        return (bytes, $"is-emri-{o.No}.pdf", null);
    }

    // ---------- Excel içe aktarma ----------

    private static object? Cell(System.Text.Json.JsonElement e) => e.ValueKind switch
    {
        System.Text.Json.JsonValueKind.Number => e.TryGetDouble(out var d) ? d : null,
        System.Text.Json.JsonValueKind.String => e.GetString(),
        System.Text.Json.JsonValueKind.True => "TRUE",
        _ => null,
    };

    private ImportPreview? Parse(ShopImportRowsInput i, out InvoiceResponse? error)
    {
        error = null;
        if (i.Rows is not { Count: > 0 }) { error = Fail("VALIDATION_ERROR", "Çalışma sayfasında satır yok."); return null; }
        if (i.Rows.Count > ShopImport.MaxRows + 12) { error = Fail("VALIDATION_ERROR", $"En çok {ShopImport.MaxRows} satır içe aktarılabilir."); return null; }
        var sheet = Clip(i.Sheet, 60) ?? "Sayfa";
        var rows = i.Rows.Select(r => (IReadOnlyList<object?>)r.Take(ShopImport.MaxCols).Select(Cell).ToList()).ToList();
        return ShopImport.Preview(sheet, rows, store.SfLegacyExists);
    }

    /// <summary>Önizleme: YAZMA YOK. Toplam / geçerli / uyarılı / inceleme / mükerrer / hatalı satır + çözümlenmiş kayıt örnekleri.</summary>
    public object ImportPreview(ShopImportRowsInput i)
    {
        var p = Parse(i, out var error);
        return p is null ? error! : new { p.Sheet, p.HeaderRow, p.Total, p.Ok, p.Warning, p.Review, p.Duplicate, p.Error, p.UnmappedHeaders, Rows = p.Rows.Take(300).ToList(), Truncated = p.Rows.Count > 300 };
    }

    /// <summary>Onaylı içe aktarma (yetkili): sunucu satırları yeniden çözümler; yalnızca ok (+ isteğe bağlı uyarılı) satırlar taslak iş emri olur; mükerrer / inceleme / hatalı atlanır.</summary>
    public object ImportCommit(ShopImportRowsInput i, string user, string? ip)
    {
        if (RequireAuthorized(user, "İçe aktarma") is { } d) return d;
        var p = Parse(i, out var error);
        if (p is null) return error!;
        var take = p.Rows.Where(r => r.Status == "ok" || (i.IncludeWarnings && r.Status == "warning")).ToList();
        var hash = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(string.Join("\n", p.Rows.Select(r => r.LegacyKey))))).ToLowerInvariant()[..16];
        var rowsIn = take.Select(r => new SfImportRowIn(r.LegacyKey, r.OrderNo!, r.ParentSuggestion, r.Customer, r.Drawing, r.Description, r.SalesOrderNo, r.Quantity!.Value, r.Unit, r.OrderDate, r.DueDate,
            r.Marks.Count > 0 ? "Excel operasyon işaretleri: " + string.Join("; ", r.Marks).Substring(0, Math.Min(string.Join("; ", r.Marks).Length, 400)) : null)).ToList();
        var (created, skipped) = store.SfCommitImport(p.Sheet, Clip(i.FileName, 120), hash, rowsIn, user);
        users.Audit(user, "shop_import", "OK", p.Sheet, ip, $"{created} yeni, {skipped} atlandı, hash {hash}");
        return new { Ok = true, Created = created, Skipped = skipped, NotImported = p.Rows.Count - take.Count };
    }
}
