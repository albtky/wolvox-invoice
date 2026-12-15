using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Partner;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;
using Wolvox.Invoice.Core.Processing;

// WOLVOX fatura entegrasyon API'si (v1).
// Yapılandırma: .env (API_KEY, API_URLS, WOLVOX_API_TARGET=test|prod, WOLVOX_* / WOLVOX_TEST_*, ALLOW_DIRECT_DB_WRITE, DRY_RUN ...)
var envPath = EnvFile.Find(AppContext.BaseDirectory) ?? EnvFile.Find(Directory.GetCurrentDirectory())
              ?? throw new InvalidOperationException(".env bulunamadı");
var root = Path.GetDirectoryName(envPath)!;
var env = EnvFile.Load(envPath);
var apiKey = env.GetValueOrDefault("API_KEY");
if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Length < 24)
    throw new InvalidOperationException(".env API_KEY tanımlı değil veya çok kısa (en az 24 karakter).");

// Çok şirketli çalışma: varsayılan şirket eski (önekli olmayan) anahtarları kullanır; diğerleri COMPANY_<kod>_… ile (docs/multi-company.md)
var companies = CompanyCatalog.FromEnv(env, root);
env = companies.Default.Env;
var options = IntegrationOptions.FromEnv(env);
var target = env.GetValueOrDefault("WOLVOX_API_TARGET", "test");
var apiUrls = WebOptions.SplitUrls(env.GetValueOrDefault("API_URLS", "http://localhost:5080"));
var web = WebOptions.FromEnv(env, root);
web.Validate(apiUrls);   // web arayüzü açıksa: ayrı port, HTTPS (ya da localhost + vekil)
var gateway = GatewayOptions.FromEnv(env);
gateway.Validate(apiUrls, web, apiKey);   // PHP geçidi açıksa: ayrı port, ayrı anahtar, dışarıya HTTPS + IP listesi
var partner = PartnerOptions.FromEnv(env);
partner.Validate(apiUrls, web, gateway, apiKey, new CompanyCatalogView(code => companies.Find(code) is not null));   // panel kapısı: ayrı port + anahtar, yalnız localhost
var db = new WolvoxReadOnlyDb(WolvoxConnectionOptions.FromEnv(env, target));
var storePath = Path.IsPathRooted(options.SubmissionDbPath) ? options.SubmissionDbPath : Path.Combine(root, options.SubmissionDbPath);
var profilePath = Path.Combine(root, "config", "wolvox-default-zeros.json");

// Windows servisi olarak çalışırken içerik kökü exe klasörüdür (System32 değil)
var builder = WebApplication.CreateBuilder(new WebApplicationOptions { Args = args, ContentRootPath = AppContext.BaseDirectory });
builder.Host.UseWindowsService(o => o.ServiceName = "WolvoxInvoiceApi");
builder.WebHost.UseUrls(string.Join(';', apiUrls
    .Concat(web.Enabled ? web.Urls : Array.Empty<string>())
    .Concat(gateway.Enabled ? gateway.Urls : Array.Empty<string>())
    .Concat(partner.Enabled ? partner.Urls : Array.Empty<string>())));
builder.Logging.AddProvider(new FileLoggerProvider(
    Path.Combine(root, "logs"),
    int.TryParse(env.GetValueOrDefault("LOG_RETENTION_DAYS"), out var keepDays) ? keepDays : 30));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = InvoiceJson.Options.PropertyNamingPolicy;
    o.SerializerOptions.DictionaryKeyPolicy = InvoiceJson.Options.DictionaryKeyPolicy;
    o.SerializerOptions.Encoder = InvoiceJson.Options.Encoder;
    foreach (var c in InvoiceJson.Options.Converters) o.SerializerOptions.Converters.Add(c);
});
builder.Services.AddSingleton(options);
builder.Services.AddSingleton<IReadOnlyDictionary<string, string>>(env);
builder.Services.AddSingleton(db);
builder.Services.AddSingleton(_ => SubmissionStore.OpenFile(storePath));
builder.Services.AddSingleton(_ => File.Exists(profilePath) ? DefaultValueProfile.Load(profilePath) : null!);
builder.Services.AddSingleton(new ApiPaths(root));
builder.Services.AddSingleton(companies);
builder.Services.AddSingleton(new CompanyInfo(companies.Default.Code, companies.Default.Name, true));
builder.Services.AddSingleton(sp => new CompanyRuntime(companies, sp, root));
builder.Services.AddSingleton<InvoiceApiService>();
// Uzaktan Destek paneli (CompanyRuntime'da da kayıtlı)
builder.Services.AddSingleton<IUzdBackend, UzdBackend>();
builder.Services.AddSingleton(sp => new UzdService(sp.GetRequiredService<SubmissionStore>(), sp.GetRequiredService<IUzdBackend>(),
    UzdSettings.FromEnv(env), options, sp.GetRequiredService<ILogger<UzdService>>())
{
    PanelConnected = partner.Allows(companies.Default.Code, companies.Default.Code),
    CompanyCode = companies.Default.Code,
});
// Satış kapısı (CompanyRuntime'da da kayıtlı): şirket başına tek örnek
builder.Services.AddSingleton(sp => new SaleService(sp.GetRequiredService<SubmissionStore>(), sp.GetRequiredService<IUzdBackend>(), options,
    sp.GetRequiredService<ILogger<SaleService>>())
{
    Enabled = partner.AllowsSales(companies.Default.Code),
    CompanyCode = companies.Default.Code,
    Admins = SaleSetup.Admins(env),
});
builder.Services.AddSingleton(sp => CompanySetup.SalesHub(sp, partner));   // satış kapısı: şirket seçimi + şirketler arası koruma
builder.Services.AddSingleton(sp => CompanySetup.PartnerHub(sp, partner));   // panel istekleri: şirket seçimi + şirketler arası koruma
builder.Services.AddSingleton(sp => CompanySetup.PartnerCari(sp, partner));   // panel cari eşitlemesi (salt okunur)
builder.Services.AddSingleton(sp => CompanySetup.PartnerCariLookup(sp, partner));   // panel numarayla cari sorgusu (salt okunur)
if (web.Enabled || gateway.Enabled) builder.AddWolvoxWeb(web, gateway, env, root);

var app = builder.Build();
app.Logger.LogInformation("Sürüm {Version}", AppVersion.Current);
app.Logger.LogInformation("WOLVOX API: hedef={Target} ({Db}), DRY_RUN={DryRun}, yazma izni={Write}, AUTO_INVOICE={Auto}, web={Web}, PHP geçidi={Gateway}",
    target, db.Options, options.DryRun, options.AllowDirectDbWrite, options.AutoInvoice, web, gateway);
if (WriteGuard.IsProduction(env, db.Options))
    app.Logger.LogWarning("PRODUCTION hedefi: {Db}. Production yazımı {State} ({Flag}); e-belge {EBelge}, EDM gönderimi {Edm}.",
        db.Options, WriteGuard.ProductionWriteEnabled(env) && options.AllowDirectDbWrite && !options.DryRun ? "AÇIK" : "kapalı",
        WriteGuard.ProductionFlag, options.EBelge ? "açık" : "kapalı", env.GetValueOrDefault("EDM_SEND_ENABLED", "false"));

// ---- Port ayrımı + web/geçit ara katmanları (ikisi de kapalıyken yalnızca /api/* hizmet verir) ----
app.UseWolvoxWeb(web, gateway, partner);
if (partner.Enabled)
{
    app.Logger.LogInformation("Panel kapısı (Uzaktan Destek): {Partner}", partner);
    app.Services.GetRequiredService<CariSnapshotService>();   // yanlış cari ayarı açılışta günlüğe yazılsın
    app.Services.GetRequiredService<CariLookupService>();
}

// ---- API anahtarı (X-Api-Key), sabit zamanlı karşılaştırma. /api/health anahtarsız ama ayrıntı vermez. ----
var keyBytes = Encoding.UTF8.GetBytes(apiKey);
app.Use(async (ctx, next) =>
{
    if (!ctx.Request.Path.StartsWithSegments("/api") || ctx.Request.Path.StartsWithSegments("/api/health")) { await next(); return; }
    var given = Encoding.UTF8.GetBytes(ctx.Request.Headers["X-Api-Key"].ToString());
    if (!CryptographicOperations.FixedTimeEquals(given, keyBytes))
    {
        ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
        await ctx.Response.WriteAsJsonAsync(new { error_code = "UNAUTHORIZED" });
        return;
    }
    await next();
});

// ---- Şirket seçimi (X-Company; yoksa varsayılan şirket) ----
app.UseCompany();

// "API-UZD-" ve "API-SAT-" kimlikleri yalnız panel / satış kapısına ayrılmıştır: /api/v1 bu kayıtları açamaz, değiştiremez, onaylayamaz
app.Use(async (ctx, next) =>
{
    var path = ctx.Request.Path.Value ?? "";
    if (!HttpMethods.IsGet(ctx.Request.Method) && path.StartsWith("/api/v1/invoices/", StringComparison.OrdinalIgnoreCase)
        && (UzdContract.IsReserved(path["/api/v1/invoices/".Length..]) || SaleContract.IsReserved(path["/api/v1/invoices/".Length..])))
    {
        ctx.Response.StatusCode = StatusCodes.Status409Conflict;
        await ctx.Response.WriteAsJsonAsync(new { error_code = ErrorCodes.RevisionNotAllowed, errors = new[] { "Bu kimlik Uzaktan Destek paneline ya da satış kapısına ayrılmıştır." } });
        return;
    }
    await next();
});
{
    var rt = app.Services.GetRequiredService<CompanyRuntime>();
    if (companies.IsMulti)
        foreach (var c in companies.Companies)
        {
            var (o, problem) = rt.OptionsOf(c);
            if (o is null) app.Logger.LogError("Şirket {Code} ({Name}) kullanılamıyor: {Problem}", c.Code, c.Name, problem);
            else app.Logger.LogInformation("Şirket {Code} ({Name}){Default}: yazma {Write}", c.Code, c.Name, c.IsDefault ? " [varsayılan]" : "",
                o.AllowDirectDbWrite && !o.DryRun ? "AÇIK" : "kapalı (salt okunur / prova)");
        }
}

static int StatusFor(ProcessingResult r) => r.ErrorCode switch
{
    null => r.Replayed ? 200 : 202,
    ErrorCodes.DuplicateRequest or ErrorCodes.RevisionNotAllowed => 409,
    ErrorCodes.NotFound => 404,
    ErrorCodes.WolvoxUnavailable or ErrorCodes.DbUnavailable => 503,
    _ => 422, // VALIDATION_ERROR, CUSTOMER_*, STOCK_NOT_FOUND, TOTAL_MISMATCH
};

static async Task<(InvoiceRequest? Req, IResult? Error)> ReadRequest(HttpRequest http)
{
    try
    {
        var req = await JsonSerializer.DeserializeAsync<InvoiceRequest>(http.Body, InvoiceJson.Options);
        return req is null ? (null, Results.BadRequest(new { error_code = ErrorCodes.ValidationError, errors = new[] { "Boş gövde." } })) : (req, null);
    }
    catch (JsonException ex)
    {
        // Tanınmayan alan, yanlış tip (ör. tutar string) vb.
        return (null, Results.BadRequest(new { error_code = ErrorCodes.ValidationError, errors = new[] { $"JSON: {ex.Message.Split('\n')[0]}" } }));
    }
}

var v1 = app.MapGroup("/api/v1");

app.MapGet("/api/health", async (InvoiceApiService svc, CancellationToken ct) =>
{
    var (storeOk, wolvoxOk) = await svc.HealthAsync(ct);
    var body = new { status = storeOk && wolvoxOk ? "ok" : "degraded", store = storeOk ? "ok" : "down", wolvox = wolvoxOk ? "ok" : "down" };
    return Results.Json(body, statusCode: storeOk && wolvoxOk ? 200 : 503);
});

v1.MapPost("/invoices", async (HttpRequest http, InvoiceApiService svc, CancellationToken ct) =>
{
    var (req, error) = await ReadRequest(http);
    if (error is not null) return error;
    if (UzdContract.IsReserved(req!.ExternalId))
        return Results.BadRequest(new { error_code = ErrorCodes.ValidationError, errors = new[] { $"external_id: \"{UzdContract.Prefix}\" öneki Uzaktan Destek paneline ayrılmıştır." } });
    if (SaleContract.IsReserved(req!.ExternalId))
        return Results.BadRequest(new { error_code = ErrorCodes.ValidationError, errors = new[] { $"external_id: \"{SaleContract.Prefix}\" öneki satış kapısına ayrılmıştır." } });
    var r = await svc.SubmitAsync(req!, ct);
    return Results.Json(InvoiceResponse.From(r), statusCode: StatusFor(r));
});

v1.MapPut("/invoices/{externalId}", async (string externalId, HttpRequest http, InvoiceApiService svc, CancellationToken ct) =>
{
    var (req, error) = await ReadRequest(http);
    if (error is not null) return error;
    if (req!.ExternalId != externalId)
        return Results.BadRequest(new { error_code = ErrorCodes.ValidationError, errors = new[] { "Gövdedeki external_id adresle aynı olmalı." } });
    var r = await svc.ReviseAsync(req, ct);
    return Results.Json(InvoiceResponse.From(r), statusCode: r.ErrorCode is null ? 200 : StatusFor(r));
});

v1.MapGet("/invoices/{externalId}", (string externalId, InvoiceApiService svc) =>
    svc.Get(externalId) is { } rec
        ? Results.Json(new
        {
            external_id = rec.ExternalId, status = rec.Status, error_code = rec.ErrorCode,
            wolvox = rec.WolvoxInvoiceId is null ? null : new { invoice_id = rec.WolvoxInvoiceId, invoice_no = rec.WolvoxInvoiceNo },
            e_invoice = rec.EdmUuid is null ? null : new { uuid = rec.EdmUuid, invoice_no = rec.EdmInvoiceNo },
            created_at = rec.CreatedAt, updated_at = rec.UpdatedAt,
        })
        : Results.NotFound(new { error_code = ErrorCodes.NotFound }));

v1.MapGet("/invoices/{externalId}/status", (string externalId, InvoiceApiService svc) =>
    svc.Get(externalId) is { } rec
        ? Results.Json(new { external_id = rec.ExternalId, status = rec.Status, error_code = rec.ErrorCode, invoice_no = rec.WolvoxInvoiceNo })
        : Results.NotFound(new { error_code = ErrorCodes.NotFound }));

v1.MapPost("/invoices/{externalId}/approve", async (string externalId, InvoiceApiService svc, CancellationToken ct) =>
{
    var r = await svc.ApproveAsync(externalId, ct);
    var code = r.ErrorCode switch
    {
        null => 200,
        ErrorCodes.NotFound => 404,
        ErrorCodes.RevisionNotAllowed => 409,
        ErrorCodes.WolvoxUnavailable => 502,
        _ => 422,
    };
    return Results.Json(r, statusCode: code);
});

v1.MapPost("/invoices/{externalId}/cancel", (string externalId, InvoiceApiService svc) =>
{
    var r = svc.Cancel(externalId);
    return Results.Json(r, statusCode: r.ErrorCode switch { null => 200, ErrorCodes.NotFound => 404, _ => 409 });
});

v1.MapPost("/invoices/{externalId}/retry", async (string externalId, InvoiceApiService svc, CancellationToken ct) =>
{
    var rec = svc.Get(externalId);
    if (rec is null) return Results.NotFound(new { error_code = ErrorCodes.NotFound });
    if (rec.Status != InvoiceStatus.Failed || rec.WolvoxInvoiceId is not null)
        return Results.Json(new { error_code = ErrorCodes.RevisionNotAllowed, errors = new[] { $"Yalnızca FAILED ve WOLVOX'a yazılmamış kayıt yeniden denenir (durum: {rec.Status})." } }, statusCode: 409);
    var r = await svc.RetryAsync(externalId, ct);
    return Results.Json(InvoiceResponse.From(r!), statusCode: StatusFor(r!));
});

// e-belge adımını yeniden dene (E_INVOICE_PENDING + EDM_ERROR; aynı UUID, EDM'de kayıt varsa yüklemez)
v1.MapPost("/invoices/{externalId}/e-invoice/retry", async (string externalId, InvoiceApiService svc, CancellationToken ct) =>
{
    var r = await svc.RetryEInvoiceAsync(externalId, ct);
    return Results.Json(r, statusCode: r.ErrorCode switch
    {
        null => 200, ErrorCodes.NotFound => 404, ErrorCodes.RevisionNotAllowed => 409, "EDM_RECORD_EXISTS" => 409, "EDM_DISABLED" => 409, "WRITE_NOT_ALLOWED" => 409, _ => 502,
    });
});

v1.MapGet("/companies", (CompanyRuntime rt) => Results.Json(CompanySetup.List(rt)));

v1.MapGet("/customers/search", async (string? tax_number, string? tc_number, string? code, WolvoxReadOnlyDb wdb, CancellationToken ct) =>
{
    var m = await new CustomerMatcher(new FirebirdCustomerLookup(wdb))
        .MatchAsync(new CustomerInfo { TaxNumber = tax_number, TcNumber = tc_number, Code = code }, ct);
    return m.Success
        ? Results.Json(new { matched_by = m.MatchedBy, customer = new { m.Customer!.Id, m.Customer.Code, m.Customer.Name, m.Customer.EInvoiceUsage, m.Customer.HasCardDiscount } })
        : Results.Json(new { error_code = m.ErrorCode, errors = new[] { m.Message } }, statusCode: m.ErrorCode == ErrorCodes.DuplicateCustomer ? 409 : 404);
});

v1.MapGet("/stocks/search", async (string code, WolvoxReadOnlyDb wdb, CancellationToken ct) =>
{
    var found = await new FirebirdStockLookup(wdb).FindByCodesAsync(new[] { code.Trim() }, ct);
    return found.TryGetValue(code.Trim(), out var s)
        ? Results.Json(new { stock = new { s.Id, s.Code, s.Name, s.Unit, s.VatRate, s.Active } })
        : Results.NotFound(new { error_code = ErrorCodes.StockNotFound });
});

app.MapWolvoxWeb(web);
app.MapWolvoxGateway(gateway);
app.MapPartner(partner);
app.MapSales(partner);

app.Run();
