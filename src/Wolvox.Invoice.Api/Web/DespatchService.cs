using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Despatches;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Edm;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Api.Web;

/// <summary>İrsaliyede kullanılan cari ve stok kartları (salt okunur). Üretimde WOLVOX; testlerde sahte.</summary>
public interface IDespatchCatalog
{
    Task<DespatchCustomer?> CustomerAsync(string code, CancellationToken ct);
    Task<DespatchStock?> StockAsync(string code, CancellationToken ct);
}

public sealed class WolvoxDespatchCatalog(WolvoxDirectory directory, WebCardService cards) : IDespatchCatalog
{
    public async Task<DespatchCustomer?> CustomerAsync(string code, CancellationToken ct)
    {
        var entry = await directory.CustomerByCodeAsync(code, ct);
        if (entry is null) return null;
        var card = await cards.ReadCustomerAsync(entry.Id, ct);
        return new DespatchCustomer(entry.Code, entry.Name, entry.TaxNumber, entry.TcNumber, card?.FirstName, card?.LastName,
            card?.TaxOffice, card?.Address, card?.District, card?.City, card?.Phone, card?.Email);
    }

    public async Task<DespatchStock?> StockAsync(string code, CancellationToken ct) =>
        await directory.StockByCodeAsync(code, ct) is { } s ? new DespatchStock(s.Code, s.Name, s.Unit) : null;
}

public sealed record DespatchFile(int Status, byte[]? Content, string Name, string ContentType, string? ErrorCode = null, string? Error = null)
{
    public static DespatchFile Fail(int status, string code, string error) => new(status, null, "", "", code, error);
}

/// <summary>
/// e-İrsaliye: önizle / kes / düzenle / iptal / sil, giden + gelen listesi, EDM'ye TASLAK yükleme ve eşitleme, XML içe aktarma,
/// faturaya bağlama. WOLVOX'a hiçbir şey yazılmaz; stok ve cari hareketi oluşmaz. GİB'e gönderim EDM portalından yapılır.
/// </summary>
public sealed partial class DespatchService(
    SubmissionStore store, IDespatchCatalog catalog, IReadOnlyDictionary<string, string> env, IntegrationOptions options,
    ApiPaths paths, WebUserStore users, ILogger<DespatchService> log, HttpMessageHandler? edmHandler = null)
{
    public const string NumberPrefix = "IRS";
    private const int ListLimit = 200, ContentPerSync = 25, MaxSyncDays = 93, MaxListDays = 366, MaxXmlBytes = 1_048_576;
    private static readonly SemaphoreSlim UploadGate = new(1, 1);   // aynı irsaliye iki kez yüklenmesin

    [GeneratedRegex("^[0-9a-f]{32}$")]
    private static partial Regex ClientIdPattern();

    [GeneratedRegex("^([DE])([0-9]{1,9})$")]
    private static partial Regex KeyPattern();

    private static object Fail(string code, params string[] errors) => new { error_code = code, errors, warnings = Array.Empty<string>() };
    private static object Fail(string code, List<string> errors, List<string> warnings) => new { error_code = code, errors, warnings };

    // ---------- yapılandırma ----------

    private (EdmOptions? Edm, EdmDespatchOptions? Despatch) Edm()
    {
        try
        {
            var edm = EdmOptions.FromEnv(env);
            return (edm, EdmDespatchOptions.FromEnv(env, edm));
        }
        catch (Exception ex) when (ex is InvalidOperationException or UriFormatException)
        {
            log.LogDebug("e-İrsaliye EDM ayarı yok: {Reason}", ex.Message);
            return (null, null);
        }
    }

    private bool Connected => Edm() is { Edm: not null, Despatch: not null };

    /// <summary>EDM'ye taslak yükleme açık mı (DRY_RUN'da kapalı).</summary>
    private bool UploadEnabled => Edm() is { Edm: { SendEnabled: true, DraftOnly: true }, Despatch: not null } && !options.DryRun;

    private UblParty? Supplier()
    {
        try { return EdmLocalConfig.LoadSupplier(paths.Root); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            log.LogDebug("Satıcı bilgisi okunamadı: {Reason}", ex.Message);
            return null;
        }
    }

    // ---------- oluşturma ----------

    private async Task<(DespatchBuild Build, DespatchCustomer? Customer)> BuildAsync(DespatchInput input, CancellationToken ct)
    {
        var code = (input.CustomerCode ?? "").Trim();
        DespatchCustomer? customer;
        var stocks = new Dictionary<string, DespatchStock?>(StringComparer.Ordinal);
        try
        {
            customer = code.Length == 0 ? null : await catalog.CustomerAsync(code, ct);
            foreach (var line in (input.Lines ?? new()).Take(DespatchRules.MaxLines))
            {
                var sc = (line.StockCode ?? "").Trim();
                if (sc.Length > 0 && !stocks.ContainsKey(sc)) stocks[sc] = await catalog.StockAsync(sc, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "İrsaliye için cari / stok okunamadı");
            return (new DespatchBuild(null, ["WOLVOX'tan cari / stok okunamadı; biraz sonra tekrar deneyin."], []), null);
        }
        var build = DespatchRules.Build(input, customer, c => stocks.GetValueOrDefault(c), DateTime.Now);
        if (Supplier() is null) build.Warnings.Add("Satıcı bilgisi eksik (config/edm-supplier.local.json): irsaliye kaydedilir ama XML ve EDM yüklemesi yapılamaz.");
        return (build, customer);
    }

    public async Task<object> PreviewAsync(DespatchInput input, CancellationToken ct)
    {
        var (b, customer) = await BuildAsync(input, ct);
        if (b.Draft is not { } d) return Fail("VALIDATION_ERROR", b.Errors, b.Warnings);
        return new
        {
            error_code = (string?)null, errors = Array.Empty<string>(), warnings = b.Warnings,
            summary = new { customer = new { code = customer!.Code, name = customer.Name }, issue_date = d.IssueDate, dispatch_date = d.DispatchDate, lines = d.Lines },
        };
    }

    public async Task<object> SubmitAsync(DespatchInput input, string user, string? ip, CancellationToken ct)
    {
        var clientId = input.ClientId ?? "";
        if (!ClientIdPattern().IsMatch(clientId)) return Fail("VALIDATION_ERROR", "client_id geçersiz.");
        if (store.GetDespatchByClientId(clientId) is { } existing) return Response(existing, true, new() { "Bu irsaliye zaten kesildi." });
        var (b, customer) = await BuildAsync(input, ct);
        if (b.Draft is not { } d) return Fail("VALIDATION_ERROR", b.Errors, b.Warnings);
        var sourceDoc = string.IsNullOrWhiteSpace(input.SourceDocumentId) ? null : input.SourceDocumentId.Trim();
        if (sourceDoc is not null && (!ClientIdPattern().IsMatch(sourceDoc) || store.GetDocument(sourceDoc) is null))
            return Fail("VALIDATION_ERROR", "Sipariş / teklif bulunamadı.");
        if (sourceDoc is not null && store.HasActiveDespatchFor(sourceDoc))
            return Fail("ALREADY_SENT", "Bu belge için zaten bir irsaliye var (İrsaliyeler sayfasından kontrol edin).");

        var now = DateTime.Now;
        var (doc, replayed) = store.AddDespatch(Apply(new DespatchDoc
        {
            ClientId = clientId, Uuid = Guid.NewGuid().ToString().ToUpperInvariant(), Customer = customer!,
            IssueTime = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture), CreatedAt = now, CreatedBy = user, SourceDocumentId = sourceDoc,
        }, customer!, d), NumberPrefix);
        if (replayed) return Response(doc, true, new() { "Bu irsaliye zaten kesildi." });
        users.Audit(user, "despatch", "CREATED", clientId, ip, "no=" + doc.LocalNo);
        return await AfterSaveAsync(doc, input.SendToEdm, b.Warnings, user, ip, ct);
    }

    private static DespatchDoc Apply(DespatchDoc doc, DespatchCustomer customer, DespatchDraft d) => doc with
    {
        Customer = customer, IssueDate = d.IssueDate, Note = d.Note, CarrierOwn = d.CarrierOwn, CarrierName = d.CarrierName,
        CarrierTaxId = d.CarrierTaxId, VehiclePlate = d.VehiclePlate, DriverName = d.DriverName, DriverTc = d.DriverTc,
        DeliveryAddress = d.DeliveryAddress, DeliveryDistrict = d.DeliveryDistrict, DeliveryCity = d.DeliveryCity,
        DeliveryPostal = d.DeliveryPostal, DispatchDate = d.DispatchDate, DispatchTime = d.DispatchTime, Lines = d.Lines,
    };

    private async Task<object> AfterSaveAsync(DespatchDoc doc, bool send, List<string> warnings, string user, string? ip, CancellationToken ct)
    {
        var edmDraft = false;
        if (send && UploadEnabled)
        {
            var up = await UploadCoreAsync(doc.Id, user, ip, ct);
            warnings.AddRange(up.Warnings);
            if (up.Error is not null) warnings.Add("İrsaliye kaydedildi ama EDM'ye yüklenemedi: " + up.Error);
            edmDraft = up.Error is null;
            doc = store.GetDespatch(doc.Id) ?? doc;
        }
        else warnings.Add("İrsaliye kaydedildi; EDM'ye yüklenmedi.");
        return Response(doc, false, warnings, edmDraft);
    }

    private static object Response(DespatchDoc d, bool replayed, List<string> warnings, bool edmDraft = false) => new
    {
        error_code = (string?)null, errors = Array.Empty<string>(), warnings, replayed, id = d.Id, despatch_no = d.Number, status = d.Status,
        edm_draft = edmDraft, customer = new { code = d.Customer.Code, name = d.Customer.Name },
    };

    // ---------- ayrıntı / düzenleme / iptal / silme ----------

    public object Get(long id)
    {
        if (store.GetDespatch(id) is not { } d) return Fail("NOT_FOUND", "İrsaliye bulunamadı.");
        return new
        {
            error_code = (string?)null, errors = Array.Empty<string>(), warnings = Array.Empty<string>(),
            editable = d.Editable, can_send_edm = d.CanSendToEdm, edm_enabled = UploadEnabled, despatch = d, no = d.Number,
        };
    }

    public async Task<object> UpdateAsync(long id, DespatchInput input, string user, string? ip, CancellationToken ct)
    {
        const string locked = "Bu irsaliye düzenlenemez (EDM'ye yüklenmiş, iptal edilmiş ya da faturaya bağlı).";
        if (store.GetDespatch(id) is not { } current) return Fail("NOT_FOUND", "İrsaliye bulunamadı.");
        if (!current.Editable) return Fail("NOT_EDITABLE", locked);
        var (b, customer) = await BuildAsync(input, ct);
        if (b.Draft is not { } d) return Fail("VALIDATION_ERROR", b.Errors, b.Warnings);
        var changed = false;
        var next = store.ChangeDespatch(id, x =>
        {
            if (!x.Editable) return null;
            changed = true;
            return Apply(x, customer!, d);
        });
        if (next is null || !changed) return Fail("NOT_EDITABLE", locked);
        users.Audit(user, "despatch_edit", "OK", next.ClientId, ip, next.LocalNo);
        return await AfterSaveAsync(next, input.SendToEdm, b.Warnings, user, ip, ct);
    }

    public object Cancel(long id, string user, string? ip)
    {
        if (store.GetDespatch(id) is not { } d) return Fail("NOT_FOUND", "İrsaliye bulunamadı.");
        if (d.Cancelled) return Fail("ALREADY_CANCELLED", "Bu irsaliye zaten iptal edilmiş.");
        string? error = null;
        store.ChangeDespatch(id, x =>
        {
            if (x.InvoiceExternalId is not null) { error = "İrsaliye bir faturaya bağlı; iptal edilemez."; return null; }
            return x with { Cancelled = true };
        });
        if (error is not null) return Fail("LINKED_TO_INVOICE", error);
        users.Audit(user, "despatch_cancel", "OK", d.ClientId, ip, d.Number);
        var warnings = d.Status == DespatchStatus.Completed || d.EdmNo is not null
            ? new[] { "İrsaliye Kolay Fatura'da iptal edildi. EDM'deki taslak silinmedi; EDM portalından silmeyi unutmayın." }
            : Array.Empty<string>();
        return new { error_code = (string?)null, errors = Array.Empty<string>(), warnings, cancelled = true, despatch_no = d.Number };
    }

    /// <summary>Yalnızca Kolay Fatura kaydını siler; EDM'e dokunulmaz.</summary>
    public object Delete(string key, string user, string? ip)
    {
        var m = KeyPattern().Match(key);
        if (!m.Success) return Fail("VALIDATION_ERROR", "Geçersiz irsaliye anahtarı.");
        var id = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        string no;
        if (m.Groups[1].Value == "D")
        {
            if (store.GetDespatch(id) is not { } d) return Fail("NOT_FOUND", "İrsaliye bulunamadı.");
            if (d.InvoiceExternalId is not null) return Fail("LINKED_TO_INVOICE", "İrsaliye bir faturaya bağlı; silinemez.");
            if (!d.Cancelled && d.Status != DespatchStatus.EdmDeleted)
                return Fail("NOT_DELETABLE", "Yalnızca iptal edilmiş ya da EDM'de silinmiş irsaliye silinebilir; önce iptal edin.");
            store.DeleteDespatch(id);
            no = d.Number;
        }
        else
        {
            if (store.GetExternalDespatch(id) is not { } e) return Fail("NOT_FOUND", "İrsaliye bulunamadı.");
            store.DeleteExternalDespatch(e, e.Source == "EDM");
            no = e.No ?? e.Uuid;
        }
        users.Audit(user, "despatch_delete", "OK", key, ip, no);
        return new { error_code = (string?)null, errors = Array.Empty<string>(), warnings = Array.Empty<string>(), deleted = true, no };
    }

    // ---------- liste ----------

    private static bool TryDate(string? s, out DateOnly d) =>
        DateOnly.TryParseExact(s, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out d);

    public object List(string? direction, string? from, string? to)
    {
        var end = DateOnly.FromDateTime(DateTime.Now);
        if (!string.IsNullOrWhiteSpace(to) && !TryDate(to, out end)) return Fail("VALIDATION_ERROR", "Tarih yyyy-MM-dd biçiminde olmalı.");
        var start = end.AddDays(-29);
        if (!string.IsNullOrWhiteSpace(from) && !TryDate(from, out start)) return Fail("VALIDATION_ERROR", "Tarih yyyy-MM-dd biçiminde olmalı.");
        if (start > end) return Fail("VALIDATION_ERROR", "Başlangıç tarihi bitiş tarihinden sonra olamaz.");
        if (end.DayNumber - start.DayNumber >= MaxListDays) return Fail("VALIDATION_ERROR", $"En fazla {MaxListDays} günlük aralık listelenir.");
        var dir = (direction ?? "").Trim().ToLowerInvariant();
        if (dir is not ("" or "out" or "in")) return Fail("VALIDATION_ERROR", "Yön 'out' (giden) ya da 'in' (gelen) olmalı.");

        var hasSupplier = Supplier() is not null;
        var items = new List<(DateOnly Date, string Key, string Direction, object Item)>();
        if (dir != "in")
            foreach (var d in store.ListDespatches(start, end))
                items.Add((d.IssueDate, "D" + d.Id, "OUT", new
                {
                    key = "D" + d.Id, id = d.Id, direction = "OUT", source = "KOLAY_FATURA", no = d.Number, uuid = d.Uuid, issue_date = d.IssueDate,
                    party_name = d.Customer.Name, party_tax_id = d.Customer.TaxId, customer_code = d.Customer.Code, plate = d.VehiclePlate,
                    driver = d.DriverName, line_count = d.Lines.Count, status = d.Status, status_desc = (string?)null, note = d.Note,
                    invoice_no = d.InvoiceNo, invoiced = d.InvoiceExternalId is not null, cancelled = d.Cancelled,
                    can_invoice = !d.Cancelled && d.InvoiceExternalId is null && d.Status != DespatchStatus.EdmDeleted,
                    has_pdf = !d.Cancelled && d.Status != DespatchStatus.EdmDeleted && (d.Status == DespatchStatus.Completed || d.EdmNo is not null),
                    has_xml = hasSupplier,
                    can_delete = d.InvoiceExternalId is null && (d.Cancelled || d.Status == DespatchStatus.EdmDeleted),
                    can_cancel = !d.Cancelled && d.InvoiceExternalId is null && d.Status != DespatchStatus.EdmDeleted,
                    can_edit = d.Editable, can_send_edm = d.CanSendToEdm,
                }));
        foreach (var e in store.ListExternalDespatches(start, end))
        {
            if (dir != "" && !e.Direction.Equals(dir, StringComparison.OrdinalIgnoreCase)) continue;
            items.Add((e.IssueDate, "E" + e.Id, e.Direction, new
            {
                key = "E" + e.Id, id = e.Id, direction = e.Direction, source = e.Source, no = e.No, uuid = e.Uuid, issue_date = e.IssueDate,
                party_name = e.PartyName, party_tax_id = e.PartyTaxId, customer_code = (string?)null, plate = e.Plate, driver = e.Driver,
                line_count = e.LineCount, status = e.Status, status_desc = e.EdmStatus, note = (string?)null, invoice_no = (string?)null,
                invoiced = false, cancelled = e.Status == DespatchStatus.EdmCancelled, can_invoice = false,
                has_pdf = e.Source == "EDM" && e.Status is not (DespatchStatus.EdmDeleted or DespatchStatus.EdmCancelled),
                has_xml = e.Xml.Length > 0, can_delete = true, can_cancel = false, can_edit = false, can_send_edm = false,
            }));
        }
        var sorted = items.OrderByDescending(x => x.Date).ThenByDescending(x => x.Key, StringComparer.Ordinal).ToList();
        return new
        {
            error_code = (string?)null, errors = Array.Empty<string>(), warnings = Array.Empty<string>(), from = start, to = end,
            count = sorted.Count, out_count = sorted.Count(x => x.Direction == "OUT"), in_count = sorted.Count(x => x.Direction == "IN"),
            edm_connected = Connected, edm_upload = UploadEnabled, items = sorted.Select(x => x.Item).ToList(),
        };
    }

    // ---------- faturaya bağlama ----------

    /// <summary>Cariye ait açık (faturaya bağlanmamış, iptal olmayan) giden irsaliyeler.</summary>
    public object Open(string? customerCode)
    {
        var code = (customerCode ?? "").Trim();
        var items = store.ListDespatchesByCustomer(code)
            .Where(d => !d.Cancelled && d.InvoiceExternalId is null && d.Status != DespatchStatus.EdmDeleted)
            .Take(500)
            .Select(d => new { id = d.Id, no = d.Number, issue_date = d.IssueDate, note = d.Note, lines = d.Lines })
            .ToList();
        return new { error_code = (string?)null, errors = Array.Empty<string>(), customer = code, items };
    }

    /// <summary>Faturaya bağlanacak irsaliyeler: aynı cari, açık, iptal değil. Sorun varsa açıklaması.</summary>
    public string? CheckForInvoice(IReadOnlyList<long> ids, string? customerCode)
    {
        if (ids.Count > 100) return "Tek faturaya en fazla 100 irsaliye bağlanabilir.";
        foreach (var id in ids.Distinct())
        {
            if (store.GetDespatch(id) is not { } d) return $"İrsaliye bulunamadı (#{id}).";
            if (!string.Equals(d.Customer.Code, customerCode?.Trim(), StringComparison.Ordinal)) return $"{d.Number} irsaliyesi bu carinin değil.";
            if (d.Cancelled) return $"{d.Number} irsaliyesi iptal edilmiş.";
            if (d.InvoiceExternalId is not null) return $"{d.Number} irsaliyesi zaten bir faturaya bağlı.";
        }
        return null;
    }

    public void RecordInvoiced(IReadOnlyList<long> ids, string externalId, string? invoiceNo, string user)
    {
        var skipped = store.AttachDespatches(ids, externalId, invoiceNo);
        users.Audit(user, "despatch_invoice", skipped.Count == 0 ? "OK" : "SKIPPED", externalId, null,
            skipped.Count == 0 ? $"{ids.Count} irsaliye" : "bağlanamayan: " + string.Join(", ", skipped));
    }

    // ---------- XML / PDF / Excel ----------

    private UblDespatchDoc Ubl(DespatchDoc d, UblParty supplier)
    {
        var c = d.Customer;
        var isVkn = !string.IsNullOrWhiteSpace(c.TaxNumber) && c.TaxNumber.Trim().Length == 10;
        var (first, last) = UblDespatch.SplitName(c.Name);
        var receiver = new UblParty(isVkn ? "VKN" : "TCKN", c.TaxId, isVkn ? c.Name : null,
            isVkn ? null : (string.IsNullOrWhiteSpace(c.FirstName) ? first : c.FirstName),
            isVkn ? null : (string.IsNullOrWhiteSpace(c.LastName) ? last : c.LastName),
            new UblAddress(c.Address, c.District, c.City, supplier.Address.Country ?? "Türkiye"), c.TaxOffice, c.Phone, c.Email);
        UblParty? carrier = null;
        if (!d.CarrierOwn)
        {
            var id = d.CarrierTaxId ?? "";
            var (cf, cl) = UblDespatch.SplitName(d.CarrierName ?? "");
            carrier = new UblParty(id.Length == 10 ? "VKN" : "TCKN", id, id.Length == 10 ? d.CarrierName : null,
                id.Length == 10 ? null : cf, id.Length == 10 ? null : cl, new UblAddress(null, null, null, "Türkiye"), null, null, null);
        }
        return new UblDespatchDoc(d.EdmNo, d.Uuid, d.IssueDate, d.IssueTime, d.Note, supplier, receiver, carrier, d.VehiclePlate, d.DriverName,
            d.DriverTc, new UblAddress(d.DeliveryAddress, d.DeliveryDistrict, d.DeliveryCity, "Türkiye", PostalZone: d.DeliveryPostal),
            d.DispatchDate, d.DispatchTime, d.Lines.Select(l => new UblDespatchLine(l.Name, l.StockCode, l.Quantity, l.Unit)).ToList());
    }

    private static string SafeName(string s) => Regex.Replace(s, "[^A-Za-z0-9._-]", "_");

    public DespatchFile Xml(string key)
    {
        var m = KeyPattern().Match(key);
        if (!m.Success) return DespatchFile.Fail(400, "VALIDATION_ERROR", "Geçersiz irsaliye anahtarı.");
        var id = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        if (m.Groups[1].Value == "E")
        {
            if (store.GetExternalDespatch(id) is not { Xml.Length: > 0 } e) return DespatchFile.Fail(404, "NOT_FOUND", "İrsaliye XML'i bulunamadı.");
            return new DespatchFile(200, Encoding.UTF8.GetBytes(e.Xml), SafeName(e.No ?? e.Uuid) + ".xml", "application/xml");
        }
        if (store.GetDespatch(id) is not { } d) return DespatchFile.Fail(404, "NOT_FOUND", "İrsaliye bulunamadı.");
        if (Supplier() is not { } supplier) return DespatchFile.Fail(503, "SUPPLIER_NOT_CONFIGURED", "Satıcı bilgisi eksik (config/edm-supplier.local.json).");
        return new DespatchFile(200, UblDespatch.ToBytes(UblDespatch.Write(Ubl(d, supplier))), SafeName(d.Number) + ".xml", "application/xml");
    }

    /// <summary>EDM'deki irsaliye PDF'i (salt okunur).</summary>
    public async Task<DespatchFile> PdfAsync(string key, CancellationToken ct)
    {
        var m = KeyPattern().Match(key);
        if (!m.Success) return DespatchFile.Fail(400, "VALIDATION_ERROR", "Geçersiz irsaliye anahtarı.");
        var id = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        string uuid, direction, name;
        if (m.Groups[1].Value == "D")
        {
            if (store.GetDespatch(id) is not { } d) return DespatchFile.Fail(404, "NOT_FOUND", "İrsaliye bulunamadı.");
            if (d.EdmNo is null && d.Status != DespatchStatus.Completed)
                return DespatchFile.Fail(409, "NO_EDOCUMENT", "Bu irsaliye EDM'ye yüklenmedi; PDF yüklendikten sonra açılır.");
            (uuid, direction, name) = (d.Uuid, "OUT", d.Number);
        }
        else
        {
            if (store.GetExternalDespatch(id) is not { } e) return DespatchFile.Fail(404, "NOT_FOUND", "İrsaliye bulunamadı.");
            (uuid, direction, name) = (e.Uuid, e.Direction, e.No ?? e.Uuid);
        }
        if (Edm() is not { Edm: { } edm, Despatch: { } despatch }) return DespatchFile.Fail(503, "EDM_NOT_CONFIGURED", "EDM e-İrsaliye adresi tanımlı değil.");
        try
        {
            await using var client = await EdmDespatchClient.LoginAsync(edm, despatch, edmHandler, ct);
            var found = await client.FindAsync(direction, uuid, null, null, "PDF", false, 1, ct);
            if (WebInvoiceService.ExtractPdf(found.FirstOrDefault()?.Content) is not { } pdf)
                return DespatchFile.Fail(404, "EDM_PDF_NOT_FOUND", "EDM'de bu irsaliyenin PDF'i bulunamadı (portalda silinmiş olabilir).");
            return new DespatchFile(200, pdf, SafeName(name) + ".pdf", "application/pdf");
        }
        catch (EdmDespatchException ex)
        {
            log.LogWarning("İrsaliye PDF alınamadı: {Message}", ex.Message);
            return DespatchFile.Fail(502, "EDM_ERROR", "EDM'ye ulaşılamadı ya da PDF okunamadı; biraz sonra tekrar deneyin.");
        }
    }

    public DespatchFile Excel(string key)
    {
        var m = KeyPattern().Match(key);
        if (!m.Success) return DespatchFile.Fail(400, "VALIDATION_ERROR", "Geçersiz irsaliye anahtarı.");
        var id = long.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
        string no;
        List<IReadOnlyList<object?>> rows;
        if (m.Groups[1].Value == "D")
        {
            if (store.GetDespatch(id) is not { } d) return DespatchFile.Fail(404, "NOT_FOUND", "İrsaliye bulunamadı.");
            no = d.Number;
            rows = d.Lines.Select(l => (IReadOnlyList<object?>)new object?[] { l.No, l.StockCode, l.Name, l.Quantity, l.Unit }).ToList();
        }
        else
        {
            if (store.GetExternalDespatch(id) is not { Xml.Length: > 0 } e) return DespatchFile.Fail(404, "NOT_FOUND", "İrsaliye bulunamadı.");
            no = e.No ?? e.Uuid;
            try
            {
                rows = UblDespatch.Parse(e.Xml).Lines.Select((l, i) => (IReadOnlyList<object?>)new object?[]
                {
                    i + 1, l.Code, l.Name, decimal.TryParse(l.Quantity, NumberStyles.Number, CultureInfo.InvariantCulture, out var q) ? q : l.Quantity, l.UnitCode,
                }).ToList();
            }
            catch (InvalidOperationException ex) { return DespatchFile.Fail(422, "UBL_ERROR", ex.Message); }
        }
        var bytes = SimpleXlsx.Write("İrsaliye", new[] { "Sıra", "Stok kodu", "Ürün", "Miktar", "Birim" }, rows, new double[] { 7, 16, 48, 12, 9 });
        return new DespatchFile(200, bytes, SafeName(no) + ".xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet");
    }

    // ---------- EDM ----------

    private sealed record Upload(List<string> Warnings, string? Error);

    public async Task<object> RetryAsync(long id, string user, string? ip, CancellationToken ct)
    {
        var up = await UploadCoreAsync(id, user, ip, ct);
        var d = store.GetDespatch(id);
        return new
        {
            error_code = up.Error is null ? null : "EDM_ERROR", errors = up.Error is null ? Array.Empty<string>() : new[] { up.Error },
            warnings = up.Warnings, status = d?.Status, despatch_no = d?.Number,
        };
    }

    /// <summary>EDM'ye taslak yükler. Çift belge koruması: ETTN kayıtta hazırdır ve yüklemeden önce EDM'de aranır.</summary>
    private async Task<Upload> UploadCoreAsync(long id, string user, string? ip, CancellationToken ct)
    {
        var warnings = new List<string>();
        await UploadGate.WaitAsync(ct);
        try
        {
            if (store.GetDespatch(id) is not { } d) return new(warnings, "İrsaliye bulunamadı.");
            if (d.Cancelled) return new(warnings, "İptal edilmiş irsaliye EDM'ye yüklenmez.");
            if (d.EdmNo is not null) { warnings.Add("Bu irsaliye zaten EDM'ye yüklenmiş."); return new(warnings, null); }
            if (!UploadEnabled) return new(warnings, "EDM yüklemesi kapalı (EDM_SEND_ENABLED=true, EDM_DRAFT_ONLY=true ve DRY_RUN=false gerekir).");
            if (Supplier() is not { } supplier) return new(warnings, "Satıcı bilgisi eksik (config/edm-supplier.local.json).");
            var (edm, despatch) = Edm();
            var ubl = UblDespatch.ToBytes(UblDespatch.Write(Ubl(d, supplier)));
            store.ChangeDespatch(id, x => x with { Status = DespatchStatus.EdmPending });
            try
            {
                await using var client = await EdmDespatchClient.LoginAsync(edm!, despatch!, edmHandler, ct);
                var found = await client.FindAsync("OUT", d.Uuid, null, null, "XML", true, 1, ct);
                string? no;
                if (found.Count > 0)
                {
                    no = found[0].Id;
                    warnings.Add("İrsaliye EDM'de zaten vardı; yeniden yüklenmedi, kayıt uzlaştırıldı.");
                }
                else
                {
                    var load = await client.LoadDraftAsync(edm!, despatch!, ubl, supplier.Id, d.Customer.TaxId, ct);
                    no = load.Id;
                    if (no is null) warnings.Add("EDM taslağı numarasız yükledi; numara EDM portalında görünür.");
                    else if (despatch!.Series is { } series && !no.StartsWith(series, StringComparison.Ordinal))
                        warnings.Add($"EDM beklenen seriyi ({series}) vermedi: {no}.");
                    if (load.Warnings is not null) warnings.Add("EDM uyarısı: " + load.Warnings);
                }
                store.ChangeDespatch(id, x => x with { EdmNo = no, Status = DespatchStatus.Completed });
                users.Audit(user, "despatch_edm", "OK", d.ClientId, ip, "no=" + (no ?? "-"));
                return new(warnings, null);
            }
            catch (EdmDespatchException ex)
            {
                users.Audit(user, "despatch_edm", "FAILED", d.ClientId, ip, ex.Message.Length > 200 ? ex.Message[..200] : ex.Message);
                return new(warnings, ex.Message);
            }
        }
        finally { UploadGate.Release(); }
    }

    /// <summary>Gelen ve giden irsaliyeleri EDM'den alır (salt okunur; okundu bilgisi değişmez).</summary>
    public async Task<object> SyncAsync(string? from, string? to, string user, string? ip, CancellationToken ct)
    {
        if (Edm() is not { Edm: { } edm, Despatch: { } despatch }) return Fail("EDM_NOT_CONFIGURED", "EDM e-İrsaliye adresi tanımlı değil.");
        if (!TryDate(from, out var f) || !TryDate(to, out var t) || f > t || t.DayNumber - f.DayNumber >= MaxSyncDays)
            return Fail("VALIDATION_ERROR", $"Tarih aralığı geçersiz (en çok {MaxSyncDays} gün).");
        int added = 0, pending = 0, gone = 0, skipped = 0;
        var warnings = new List<string>();
        try
        {
            await using var client = await EdmDespatchClient.LoginAsync(edm, despatch, edmHandler, ct);
            foreach (var dir in new[] { "IN", "OUT" })
            {
                var page = await client.FindAsync(dir, null, f, t, "XML", true, ListLimit, ct);
                if (page.Count >= ListLimit) warnings.Add((dir == "IN" ? "Gelen" : "Giden") + $" irsaliyeler ilk {ListLimit} kayıtla sınırlı; aralığı daraltın.");
                var budget = ContentPerSync;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var p in page)
                {
                    if (p.Uuid is not { } uuid) continue;
                    seen.Add(uuid);
                    NoteStatus(dir, uuid, p);
                    if (store.FindExternalDespatch(dir, uuid) is not null || store.IsDespatchIgnored(dir, uuid)) continue;
                    if (dir == "OUT" && store.IsDespatchUuid(uuid)) continue;   // Kolay Fatura'dan kesilen
                    if (p.Cancelled) { skipped++; continue; }
                    if (budget-- <= 0) { pending++; continue; }
                    var full = await client.FindAsync(dir, uuid, null, null, "XML", false, 1, ct);
                    if (full.FirstOrDefault()?.Content is not { } content) { pending++; continue; }
                    var error = Store(dir, Encoding.UTF8.GetString(content), "EDM", p.StatusText, out var saved);
                    if (saved) added++;
                    else if (error is not null) warnings.Add($"{p.Id ?? uuid}: {error}");
                }
                if (page.Count < ListLimit) gone += await ReconcileAsync(client, dir, f, t, seen, ct);
            }
        }
        catch (EdmDespatchException ex)
        {
            users.Audit(user, "despatch_sync", "EDM_ERROR", null, ip, ex.Message.Length > 200 ? ex.Message[..200] : ex.Message);
            return new { error_code = "EDM_ERROR", errors = new[] { ex.Message }, warnings, @new = added };
        }
        if (pending > 0) warnings.Add($"{pending} irsaliyenin XML'i henüz indirilmedi (tekrar güncelleyince devam eder).");
        if (gone > 0) warnings.Add($"{gone} irsaliye EDM'de bulunamadı; 'EDM'de silinmiş' olarak işaretlendi.");
        if (skipped > 0) warnings.Add($"{skipped} irsaliye EDM'de iptal edilmiş; alınmadı.");
        users.Audit(user, "despatch_sync", "OK", null, ip, $"{from}..{to} yeni={added}");
        return new { error_code = (string?)null, errors = Array.Empty<string>(), warnings, @new = added };
    }

    private void NoteStatus(string direction, string uuid, EdmDespatchRecord p)
    {
        if (store.FindExternalDespatch(direction, uuid) is { } e)
        {
            var status = e.Status;
            if (p.Cancelled && status != DespatchStatus.EdmDeleted) status = DespatchStatus.EdmCancelled;
            else if (!p.Cancelled && status == DespatchStatus.EdmCancelled) status = DespatchStatus.FromEdm;
            store.UpdateExternalDespatch(e with { EdmStatus = p.StatusText, Status = status });
        }
    }

    /// <summary>Aralıkta EDM listesinde görünmeyen kayıtları tek tek sorar; gerçekten yoksa 'EDM'de silinmiş' işaretler.</summary>
    private async Task<int> ReconcileAsync(EdmDespatchClient client, string direction, DateOnly from, DateOnly to, HashSet<string> seen, CancellationToken ct)
    {
        var marked = 0;
        var budget = ContentPerSync;
        async Task<bool> GoneAsync(string uuid) => (await client.FindAsync(direction, uuid, null, null, "XML", true, 1, ct)).Count == 0;
        if (direction == "OUT")
        {
            foreach (var d in store.ListDespatches(from, to).Where(d => !d.Cancelled && d.Status is DespatchStatus.Completed or DespatchStatus.EdmDeleted))
            {
                var deleted = d.Status == DespatchStatus.EdmDeleted;
                if (seen.Contains(d.Uuid))
                {
                    if (deleted) store.ChangeDespatch(d.Id, x => x with { Status = DespatchStatus.Completed });
                }
                else if (!deleted && budget-- > 0 && await GoneAsync(d.Uuid))
                {
                    store.ChangeDespatch(d.Id, x => x with { Status = DespatchStatus.EdmDeleted });
                    marked++;
                }
            }
        }
        else
        {
            foreach (var e in store.ListExternalDespatches(from, to).Where(e => e.Source == "EDM" && e.Direction == "IN"))
            {
                var deleted = e.Status == DespatchStatus.EdmDeleted;
                if (seen.Contains(e.Uuid))
                {
                    if (deleted) store.UpdateExternalDespatch(e with { Status = DespatchStatus.FromEdm });
                }
                else if (!deleted && budget-- > 0 && await GoneAsync(e.Uuid))
                {
                    store.UpdateExternalDespatch(e with { Status = DespatchStatus.EdmDeleted });
                    marked++;
                }
            }
        }
        return marked;
    }

    // ---------- XML içe aktarma ----------

    private string? Store(string direction, string xml, string source, string? edmStatus, out bool saved)
    {
        saved = false;
        ParsedDespatch p;
        try { p = UblDespatch.Parse(xml); }
        catch (InvalidOperationException ex) { return ex.Message; }
        var incoming = direction == "IN";
        saved = store.AddExternalDespatch(new DespatchExternal
        {
            Direction = direction, Uuid = p.Uuid, No = p.No, IssueDate = p.IssueDate,
            PartyTaxId = incoming ? p.SupplierTaxId : p.CustomerTaxId, PartyName = incoming ? p.SupplierName : p.CustomerName,
            Plate = p.Plate, Driver = p.Driver, LineCount = p.Lines.Count,
            Status = source == "EDM" ? DespatchStatus.FromEdm : DespatchStatus.Imported, EdmStatus = edmStatus, Source = source, Xml = xml,
        }) is not null;
        return saved ? null : "Bu irsaliye zaten içe aktarılmış.";
    }

    public object Import(string? direction, string? xml, string user, string? ip)
    {
        var dir = (direction ?? "").Trim().ToUpperInvariant();
        if (dir is not ("IN" or "OUT")) return Fail("VALIDATION_ERROR", "Yön 'IN' (gelen) ya da 'OUT' (giden) olmalı.");
        if (string.IsNullOrWhiteSpace(xml) || Encoding.UTF8.GetByteCount(xml) > MaxXmlBytes) return Fail("VALIDATION_ERROR", "XML boş ya da 1 MB'tan büyük.");
        if (Store(dir, xml, "IMPORT", null, out var saved) is { } error)
            return Fail(saved ? "VALIDATION_ERROR" : error.Contains("zaten", StringComparison.Ordinal) ? "ALREADY_IMPORTED" : "VALIDATION_ERROR", error);
        users.Audit(user, "despatch_import", "OK", null, ip, dir);
        return new { error_code = (string?)null, errors = Array.Empty<string>(), warnings = Array.Empty<string>(), imported = true };
    }

    // ---------- ayarlar ----------

    public object Defaults() => new { error_code = (string?)null, errors = Array.Empty<string>(), defaults = store.DespatchDefaultValues(), edm_upload = UploadEnabled };

    public object SaveDefaults(DespatchDefaults? input, string user, string? ip)
    {
        var (value, errors) = DespatchRules.Defaults(input);
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors, new());
        store.SaveDespatchDefaults(value);
        users.Audit(user, "despatch_defaults", "OK", null, ip, value.VehiclePlate);
        return new { error_code = (string?)null, errors = Array.Empty<string>(), warnings = Array.Empty<string>(), defaults = value };
    }
}
