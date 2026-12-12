// Arayüz deneme sunucusu: GERÇEK ProductionEndpoints + ProductionService + DocumentService + DocumentPdfService (PDF şablonu) + CompanyProfileService + ModuleService
// (ModuleGuard filtresi dahil) + SubmissionStore + arayüz dosyaları (wwwroot). Yalnızca WOLVOX (Firebird) sahtedir: cari / stok kartları önceden yüklü, bakiye ve satır
// fiyatı bellekte. Ayarlar uçları PHP sitesindeki yönetici akışını taklit eder (şifre "pw-ok"). Veri bellekte; kapanınca silinir.
// Kullanım: dotnet UiHarness.dll <wwwroot yolu> <port>   (ayrıntı: README.md)
using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Despatches;
using Wolvox.Invoice.Edm.Ubl;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;

var wwwroot = args[0];
var port = int.Parse(args[1]);
var builder = WebApplication.CreateBuilder();
builder.WebHost.UseUrls($"http://127.0.0.1:{port}");
builder.Logging.SetMinimumLevel(LogLevel.Warning);
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = InvoiceJson.Options.PropertyNamingPolicy;
    o.SerializerOptions.DictionaryKeyPolicy = InvoiceJson.Options.DictionaryKeyPolicy;
    o.SerializerOptions.Encoder = InvoiceJson.Options.Encoder;
    foreach (var c in InvoiceJson.Options.Converters) o.SerializerOptions.Converters.Add(c);
});

var store = SubmissionStore.OpenInMemory();
var users = WebUserStore.OpenInMemory();
var dir = new WolvoxDirectory(null!, TimeSpan.FromDays(1));
dir.Prime(
    [new WolvoxDirectory.CustomerEntry(1, "PBE1", "ACME LTD", "1234567890", null, "KOCAELİ", 1, false),
     new WolvoxDirectory.CustomerEntry(2, "TED1", "TEDARİKÇİ A.Ş.", "9876543210", null, "İSTANBUL", 1, false)],
    [new WolvoxDirectory.StockEntry(1, "MAMUL1", "Mamul Kutu", "8690000000011", "ADET", 20),
     new WolvoxDirectory.StockEntry(2, "HAM1", "Ham madde 1", null, "KG", 20),
     new WolvoxDirectory.StockEntry(3, "HAM2", "Ham madde 2", null, "ADET", 20)]);
var balances = new ConcurrentDictionary<string, decimal>(new Dictionary<string, decimal> { ["HAM1"] = 100m, ["HAM2"] = 100m });
var documents = new DocumentService(store, dir, new IntegrationOptions(), users, NullLogger<DocumentService>.Instance);
var company = new CompanyInfo("001", "Prodos Bilişim", true);
var modules = new ModuleService(store, users, NullLogger<ModuleService>.Instance);
var profiles = new CompanyProfileService(store, new ApiPaths(Path.Combine(Path.GetTempPath(), "kf-harness-" + Guid.NewGuid().ToString("N"))), company, new Dictionary<string, string>(), users,
    NullLogger<CompanyProfileService>.Instance);
var pdfs = new DocumentPdfService(store, profiles, dir, new HarnessContacts(), users, NullLogger<DocumentPdfService>.Instance);
var linePrices = new Dictionary<string, decimal>(StringComparer.Ordinal) { ["MAMUL1"] = 100m, ["HAM1"] = 12.5m };
var prod = new HarnessProduction(store, dir, documents, users, new Dictionary<string, string> { ["PRODUCTION_ADMINS"] = "admin" }, balances);
// e-İrsaliye: gerçek DespatchService + uçlar; cari / stok kartları ve EDM sahte (yalnızca taslak yükleme ve PDF yanıtı)
var despatchRoot = Path.Combine(Path.GetTempPath(), "kf-harness-ds-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(despatchRoot, "config"));
File.WriteAllText(EdmLocalConfig.SupplierPath(despatchRoot), JsonSerializer.Serialize(new UblParty("VKN", "1234567890", "DENEME SATICI", null, null,
    new UblAddress("Cadde 1", "İZMİT", "KOCAELİ", "Türkiye"), "Alemdar", null, null)));
var despatchEnv = new Dictionary<string, string> { ["EDM_API_URL"] = "https://edm.invalid/EFaturaEDM/EFaturaEDM.svc", ["EDM_API_USER"] = "u",
    ["EDM_API_PASSWORD"] = "p", ["EDM_SEND_ENABLED"] = "true", ["EDM_DRAFT_ONLY"] = "true" };
builder.Services.AddSingleton(new DespatchService(store, new HarnessDespatchCatalog(), despatchEnv, new IntegrationOptions { DryRun = false },
    new ApiPaths(despatchRoot), users, NullLogger<DespatchService>.Instance, new HarnessEdm()));
builder.Services.AddSingleton(store);
builder.Services.AddSingleton(documents);
builder.Services.AddSingleton(modules);
builder.Services.AddSingleton<ProductionService>(prod);

var app = builder.Build();
var files = new PhysicalFileProvider(wwwroot);
app.UseDefaultFiles(new DefaultFilesOptions { FileProvider = files });
app.UseStaticFiles(new StaticFileOptions { FileProvider = files });

static string U(HttpContext c) => c.Request.Headers["X-Test-User"].FirstOrDefault() ?? "admin";
var api = app.MapGroup("/web/api").AddEndpointFilter(ModuleGuard.Filter);   // gerçek modül koruması (pasif modülün uçları 423)
api.MapGet("/csrf", () => Results.Json(new { token = "t", totp = false }));
api.MapGet("/companies", () => Results.Json(new { companies = new[] { new { code = "001", name = "Prodos" } }, multi = false, default_company = "001" }));
api.MapGet("/me", (HttpContext c) => Results.Json(new { username = U(c), display_name = U(c), target = "test", dry_run = true, write_allowed = false, e_belge = false, ai = false,
    today = DateTime.Today.ToString("yyyy-MM-dd"), max_backdate_days = 7, vat_rates = new[] { 0, 1, 10, 20 }, company = new { code = "001", name = "Prodos Bilişim" },
    settings = true, modules = modules.Client() }));
api.MapGet("/customers", async (string? q) => Results.Json((await dir.SearchCustomersAsync(q, 20)).Select(h =>
    new { h.Entry.Id, h.Entry.Code, h.Entry.Name, tax_number = h.Entry.TaxNumber, tc_number = h.Entry.TcNumber, city = h.Entry.City, suggested = h.Suggested }).ToList()));
api.MapGet("/stocks", async (string? q) => Results.Json((await dir.SearchStocksAsync(q, 20)).Select(h =>
    new { h.Entry.Id, h.Entry.Code, h.Entry.Name, h.Entry.Barcode, h.Entry.Unit, vat_rate = h.Entry.VatRate, suggested = h.Suggested }).ToList()));
api.MapGet("/stockcount/depots", () => Results.Json(new { items = new[] { "MERKEZ", "ATÖLYE" }, main = "MERKEZ" }));
api.MapGet("/documents", (string? type, string? status, string? q) => Results.Json(documents.List(type, status, q)));
api.MapPost("/documents", async (DocumentInputDto i, HttpContext c, CancellationToken ct) => Results.Json(await documents.SaveAsync(i, U(c), null, ct)));
api.MapGet("/documents/{id}/pdf", async (string id, HttpContext c, CancellationToken ct) =>
{
    var r = await pdfs.BuildAsync(id, U(c), null, ct);
    return r.Content is { } pdf ? Results.File(pdf, "application/pdf", r.FileName) : Results.Json(new { error_code = r.ErrorCode, errors = new[] { r.Error } }, statusCode: r.Status);
});
// Satır fiyatı: gerçek uç stok kartının satış fiyatı 1'ini WOLVOX'tan okur; burada bellekteki sahte fiyat (MAMUL1 100, HAM1 12,5; diğerleri fiyatsız)
api.MapGet("/documents/price", (string? type, string? code) =>
{
    if (!DocumentService.IsKnownType(type)) return Results.Json(DocumentService.BadPriceType(), statusCode: 400);
    object? item = code is not null && linePrices.TryGetValue(code, out var p) ? new { code, price_excl = p, currency = "TRY" } : null;
    return Results.Json(new { item });
});
api.MapGet("/documents/{id}", (string id) => Results.Json(documents.Get(id)));
api.MapPost("/documents/{id}/status", (string id, DocumentStatusDto i, HttpContext c) => Results.Json(documents.SetStatus(id, i, U(c), null)));
api.MapPost("/documents/{id}/to-order", (string id, HttpContext c) => Results.Json(documents.ToOrder(id, U(c), null)));

ProductionEndpoints.Map(api, U, _ => "127.0.0.1", rb => rb);
DespatchEndpoints.Map(api, U, _ => "127.0.0.1", _ => { });

// ---- deneme kancaları (gerçek uygulamada yok) ----
api.MapPost("/__test/balance", (BalanceBody b) => { balances[b.Code] = b.Qty; return Results.Json(new { ok = true }); });
// Fatura sihirbazının gerçek etkisi: kapı denetimi + belge FATURALANDI
api.MapPost("/__test/invoice", (InvoiceBody b) =>
{
    var err = documents.CheckForInvoice(b.OrderId);
    if (err is not null) return Results.Json(new { error_code = "NOT_ALLOWED", errors = new[] { err } });
    return Results.Json(new { ok = documents.RecordInvoiced(b.OrderId, "EXT-" + b.OrderId[..6], "PBE2026000000" + Random.Shared.Next(100, 999), "admin") });
});
api.MapPost("/__test/collection", (CollectionBody b) =>
{
    var id = "col-" + Guid.NewGuid().ToString("N")[..8];
    store.TryBeginCollection(new CollectionEntry(id, "collection", 1, "PBE1", "ACME LTD", b.Amount, null, null, null, "KASA", "Havale", DateTimeOffset.Now, CollectionStatus.Posting, null, null, "tester", DateTimeOffset.Now, null));
    store.FinishCollection(id, 1000 + Random.Shared.Next(1, 999), "CH" + Random.Shared.Next(1000, 9999), null);
    return Results.Json(new { id });
});
api.MapGet("/__test/state", () => Results.Json(new
{
    orders = store.ListDocuments(DocumentType.Order, null, null).Count,
    quotes = store.ListDocuments(DocumentType.Quote, null, null).Count,
    work_orders = store.ListProdWorkOrders(null).Count,
    moves = store.ListProdWorkOrders(null).Sum(w => store.ListProdMoves(w.Id).Count),
}));
// ---- Ayarlar (PHP sitesindeki yönetici akışının karşılığı; şifre denetimi PHP'de olur → burada "pw-ok") ----
static async Task<(T? Dto, IResult? Error)> AdminBody<T>(HttpContext c) where T : class
{
    var raw = await new StreamReader(c.Request.Body).ReadToEndAsync();
    var node = System.Text.Json.Nodes.JsonNode.Parse(raw)!.AsObject();
    var pw = node["current_password"]?.GetValue<string>();
    node.Remove("current_password");   // PHP şifreyi doğrulayıp geçide iletmez
    if (pw != "pw-ok") return (null, Results.Json(new { error_code = "BAD_PASSWORD", errors = new[] { "Şifre doğrulanamadı." } }));
    return (JsonSerializer.Deserialize<T>(node.ToJsonString(), InvoiceJson.Options), null);
}
api.MapGet("/settings", (HttpContext c) => Results.Json(new
{
    me = new { username = U(c), display_name = U(c), email = "admin@example.com", is_admin = U(c) == "admin", methods = new { totp = false, whatsapp = false, email = true } },
    mail = new { source = "none", enabled = false, transport = "smtp", from = "", from_name = "", host = "", port = 465, user = "", password_set = false },
    users = Array.Empty<object>(),
}));
api.MapGet("/settings/modules", () => Results.Json(modules.List()));
api.MapPost("/settings/modules", async (HttpContext c) =>
{
    var (dto, err) = await AdminBody<ModuleSaveInput>(c);
    return err ?? Results.Json(modules.Save(dto!, U(c), null));
});
api.MapGet("/settings/company-profile", () => Results.Json(profiles.Get()));
api.MapPost("/settings/company-profile", async (HttpContext c) =>
{
    var (dto, err) = await AdminBody<CompanyProfileInput>(c);
    return err ?? Results.Json(profiles.Save(dto!, U(c), null));
});
api.MapPost("/settings/company-profile/logo", async (HttpContext c) =>
{
    var (dto, err) = await AdminBody<CompanyLogoInput>(c);
    return err ?? Results.Json(profiles.SetLogo(dto!, U(c), null));
});
api.MapPost("/settings/company-profile/logo/delete", async (HttpContext c) =>
{
    var (dto, err) = await AdminBody<CompanyLogoInput>(c);
    return err ?? Results.Json(profiles.ClearLogo(U(c), null));
});
// deneme kancası: modül durumunu arayüz dışından değiştirir (başka bir yöneticinin başka sekmeden değiştirmesini taklit eder)
api.MapPost("/__test/module", (ModuleSaveInput i) => Results.Json(modules.Save(i, "baska-yonetici", null)));

// Yazan uçların modül korumasını denemek için: gerçek Banka ucu WOLVOX'sız çalışmaz, burada boş yanıt (ModuleGuard yine de önce çalışır)
api.MapPost("/bank/import", () => Results.Json(new { ok = true }));
api.MapGet("/bank", () => Results.Json(new { rows = Array.Empty<object>(), account_map = new { }, counts = new { @new = 0, assigned = 0, posted = 0, skipped = 0 }, truncated = false }));
api.MapGet("/bank/accounts", () => Results.Json(new { accounts = Array.Empty<object>(), map = new { } }));
api.MapPost("/preview", () => Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Önizleme deneme sunucusunda yok." } }));
api.MapGet("/{**rest}", () => Results.Json(new { items = Array.Empty<object>() }));

app.Run();

sealed record BalanceBody(string Code, decimal Qty);

/// <summary>Cari kartı iletişim bilgisi: WOLVOX yerine sabit değerler (PDF "Sayın" bloğunun dolması için).</summary>
sealed class HarnessContacts : ICustomerContactReader
{
    public Task<CustomerContact?> ReadAsync(long customerId, CancellationToken ct) =>
        Task.FromResult<CustomerContact?>(new CustomerContact("Sanayi Mah. 12. Sk. No:5 Gebze / Kocaeli", "Gebze", "0262 000 00 00", "muhasebe@acme.example"));
}
sealed record InvoiceBody(string OrderId);

sealed class HarnessDespatchCatalog : IDespatchCatalog
{
    public Task<DespatchCustomer?> CustomerAsync(string code, CancellationToken ct) => Task.FromResult<DespatchCustomer?>(code != "PBE1" ? null
        : new DespatchCustomer("PBE1", "ACME LTD", "1234567890", null, null, null, "Gebze", "Sanayi Mah. 12. Sk. No:5", "Gebze", "Kocaeli", null, null));
    public Task<DespatchStock?> StockAsync(string code, CancellationToken ct) => Task.FromResult<DespatchStock?>(code switch
    {
        "MAMUL1" => new DespatchStock("MAMUL1", "Mamul Kutu", "ADET"), "HAM1" => new DespatchStock("HAM1", "Ham madde 1", "KG"), _ => null,
    });
}

sealed class HarnessEdm : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var action = request.Headers.GetValues("SOAPAction").Single().Trim('"');
        var sent = await request.Content!.ReadAsStringAsync(ct);
        var pdf = Convert.ToBase64String("%PDF-1.4\n1 0 obj<</Type/Catalog/Pages 2 0 R>>endobj 2 0 obj<</Type/Pages/Kids[3 0 R]/Count 1>>endobj 3 0 obj<</Type/Page/Parent 2 0 R/MediaBox[0 0 200 200]>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF"u8);
        var body = action switch
        {
            "LoginRequest" => "<SESSION_ID>s1</SESSION_ID>",
            "LoadDespatchRequest" => "<REQUEST_RETURN><RETURN_CODE>0</RETURN_CODE></REQUEST_RETURN><DESPATCH ID=\"IRS2026000000001\"/>",
            "GetDespatchRequest" when sent.Contains(">PDF<") => $"<DESPATCH ID=\"IRS2026000000001\"><CONTENT>{pdf}</CONTENT></DESPATCH>",
            _ => "",
        };
        return new HttpResponseMessage(System.Net.HttpStatusCode.OK)
        {
            Content = new StringContent($"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><r>{body}</r></s:Body></s:Envelope>", System.Text.Encoding.UTF8, "text/xml"),
        };
    }
}
sealed record CollectionBody(decimal Amount);

sealed class HarnessProduction(SubmissionStore store, WolvoxDirectory dir, DocumentService documents, WebUserStore users, IReadOnlyDictionary<string, string> env, ConcurrentDictionary<string, decimal> balances)
    : ProductionService(store, null!, dir, documents, users, env)
{
    protected override Task<IReadOnlyList<string>> DepotNamesAsync(CancellationToken ct) => Task.FromResult<IReadOnlyList<string>>(["MERKEZ", "ATÖLYE"]);
    protected override Task<Dictionary<string, decimal>> BalancesAsync(IEnumerable<string> stockCodes, string? depo, CancellationToken ct) =>
        Task.FromResult(stockCodes.Distinct().ToDictionary(c => c, c => balances.GetValueOrDefault(c), StringComparer.Ordinal));
}
