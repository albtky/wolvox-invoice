using System.Net;
using System.Security.Cryptography;
using System.Text;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Recurring;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// PHP geçidi uçları (/gateway/v1). Web arayüzüyle aynı iş mantığı (WebInvoiceService) ve aynı JSON; fark yalnızca kimlikte:
/// tarayıcı oturumu yerine PHP sunucusunun anahtarı (X-Gateway-Key) + kaynak IP listesi. Kullanıcıyı PHP bildirir
/// (X-Web-User, X-Web-Client-Ip); işlem kaydına "php:&lt;kullanıcı&gt;" olarak yazılır. WOLVOX yazımı web arayüzüyle aynı
/// servislerden (fatura: onay akışı; kart: WebCardService), aynı WriteGuard / DRY_RUN korumasıyla.
/// </summary>
public static class GatewaySetup
{
    public const string KeyHeader = "X-Gateway-Key";
    public const string UserHeader = "X-Web-User";
    public const string ClientIpHeader = "X-Web-Client-Ip";
    public const string AuditPrefix = "php:";

    /// <summary>Kaynak IP + anahtar. Reddedilirse yanıt yazılmıştır (403 / 401).</summary>
    public static async Task<bool> AuthorizeAsync(HttpContext ctx, GatewayOptions gateway)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (!gateway.IsAllowed(ip))
        {
            Log(ctx).LogWarning("Geçit: izinsiz IP {Ip} {Path}", ip, ctx.Request.Path);
            ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
            await ctx.Response.WriteAsJsonAsync(new { error_code = "FORBIDDEN" });
            return false;
        }
        var given = Encoding.UTF8.GetBytes(ctx.Request.Headers[KeyHeader].ToString());
        if (!CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(gateway.Key ?? "")) || given.Length == 0)
        {
            Log(ctx).LogWarning("Geçit: anahtar hatalı, IP {Ip} {Path}", ip, ctx.Request.Path);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error_code = "UNAUTHORIZED" });
            return false;
        }
        return true;
    }

    /// <summary>PHP'nin bildirdiği kullanıcı adı (web kullanıcı adı kuralı); geçersizse null.</summary>
    public static string? WebUser(HttpContext ctx)
    {
        var u = ctx.Request.Headers[UserHeader].ToString().Trim();
        return u.Length > 0 && WebUserStore.UsernameProblem(u) is null ? u : null;
    }

    /// <summary>Son kullanıcının IP'si (PHP bildirir; kayıt için). Geçersizse null.</summary>
    public static string? ClientIp(HttpContext ctx) =>
        IPAddress.TryParse(ctx.Request.Headers[ClientIpHeader].ToString().Trim(), out var a) ? a.ToString() : null;

    public static void MapWolvoxGateway(this WebApplication app, GatewayOptions gateway)
    {
        if (!gateway.Enabled) return;
        var g = app.MapGroup("/gateway/v1").RequireRateLimiting("gateway").AddEndpointFilter(RequireUser).AddEndpointFilter(ModuleGuard.Filter);   // pasif modülün uçları 423 MODULE_INACTIVE

        g.MapGet("/config", (IntegrationOptions o, IReadOnlyDictionary<string, string> env, WebInvoiceService svc, WebCardService cards, ModuleService modules,
                Partner.UzdService uzd, Partner.SaleService sale) =>
            Results.Json(WebSetup.ClientConfig(o, env, svc, cards, modules, uzd, sale)));

        // Şirket listesi (şirket seçici); şirketten bağımsız
        g.MapGet("/companies", (CompanyRuntime rt) => Results.Json(CompanySetup.List(rt)));

        g.MapGet("/customers/list", async (string? q, int? page, int? size, string? number, string? missing, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.ListCustomersAsync(q, page, size, number, missing, ct)));
        g.MapGet("/stocks/list", async (string? q, int? page, int? size, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.ListStocksAsync(q, page, size, ct)));
        g.MapGet("/customers", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchCustomersAsync(q, ct)));

        g.MapGet("/stocks", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchStocksAsync(q, ct)));

        g.MapPost("/cards/stocks/label", async (LabelRequest r, HttpContext ctx, AiLabelReader reader, WebUserStore users, CancellationToken ct) =>
            await AiLabelReader.HandleAsync(r, reader, users, AuditUser(ctx), ClientIp(ctx), ct)).RequireRateLimiting("gateway-ai");

        g.MapPost("/cards/stocks/market-paste", (MarketPasteRequest r, HttpContext ctx, WebUserStore users) =>
            MarketPasteParser.Handle(r, users, AuditUser(ctx), ClientIp(ctx)));

        g.MapPost("/cards/stocks/market-search", async (MarketSearchRequest r, HttpContext ctx, WebUserStore users, CancellationToken ct) =>
            await MarketSearch.HandleAsync(r, users, AuditUser(ctx), ClientIp(ctx), ct)).RequireRateLimiting("gateway-ai");

        g.MapGet("/prices/lookup", async (string? code, PriceLookupService svc, CancellationToken ct) =>
            Results.Json(await svc.LookupAsync(code, ct)));

        g.MapGet("/rate", async (WebInvoiceService svc, CancellationToken ct) => Results.Json(await svc.RateAsync(ct)));

        g.MapPost("/parse", async (WebMessage b, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
        {
            var msg = b.Message?.Trim() ?? "";
            if (msg.Length == 0 || msg.Length > AiInvoiceParser.MaxMessageLength)
                return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { $"Mesaj 1-{AiInvoiceParser.MaxMessageLength} karakter olmalı." } }, statusCode: 400);
            try { return Results.Json(await svc.ParseAsync(msg, AuditUser(ctx), ClientIp(ctx), ct)); }
            catch (AiUnavailableException ex) { return Results.Json(new { error_code = "AI_UNAVAILABLE", errors = new[] { ex.Message } }, statusCode: 503); }
        }).RequireRateLimiting("gateway-ai");

        g.MapPost("/preview", async (WebInvoiceDraft d, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(d, ct)));

        g.MapPost("/invoices", async (WebInvoiceDraft d, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SubmitAsync(d, AuditUser(ctx), ClientIp(ctx), ct)));

        // Uzaktan Destek: panelden gelen taslakların listesi, ayrıntı, onay, ret
        Partner.PartnerSetup.MapUzdStaff(g, ctx => WebUser(ctx)!, AuditUser, ClientIp, r => r.RequireRateLimiting("gateway-ai"));
        Partner.SaleSetup.MapSaleStaff(g, ctx => WebUser(ctx)!, AuditUser, ClientIp, r => r.RequireRateLimiting("gateway-ai"));

        g.MapGet("/invoices/recent", async (WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.RecentAsync(WebInvoiceService.RecentCount, ct)));

        g.MapGet("/invoices", async (string? from, string? to, string? include, WebInvoiceService svc, CancellationToken ct) =>
            await WebSetup.InvoiceList(from, to, include, svc, ct));

        // WOLVOX'ta kesilmiş gönderilmemiş faturayı EDM'ye taslak yükle (WOLVOX'a numara yazar; GİB'e gönderim yok)
        g.MapPost("/invoices/{externalId}/edm-draft", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SendWolvoxToEdmAsync(externalId, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");

        // Kolay Fatura'dan kesilip EDM adımı başarısız kalmış faturayı (e-Belge bekliyor) aynı UUID ile EDM'ye yeniden yükle
        g.MapPost("/invoices/{externalId}/edm-retry", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.RetryEdmAsync(externalId, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");

        // Çöp kutusu: WOLVOX'ta silinmiş/iptal edilmiş faturanın Kolay Fatura kaydını listelerden kaldır (WOLVOX/EDM'ye dokunmaz)
        g.MapPost("/invoices/{externalId}/delete", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.DeleteRecordAsync(externalId, AuditUser(ctx), ClientIp(ctx), ct)));

        // EDM'den fatura PDF'i (yalnızca okuma); kullanıcı başına sınır yapay zekâ ile aynı (her istek EDM oturumu açar)
        g.MapGet("/invoices/{externalId}/pdf", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            WebSetup.PdfResponse(await svc.PdfAsync(externalId, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");

        // Gelen faturalar (EDM gelen kutusu, yalnızca okuma)
        g.MapGet("/incoming", async (string? from, string? to, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            await WebSetup.IncomingList(from, to, AuditUser(ctx), ClientIp(ctx), svc, ct)).RequireRateLimiting("gateway-ai");
        g.MapGet("/incoming/{uuid}/pdf", async (string uuid, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            WebSetup.PdfResponse(await svc.IncomingPdfAsync(uuid, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        // Toplu PDF: seçilen gelen faturaların PDF'leri (en çok 10; tarayıcı parçalara bölüp tek ZIP yapar; yalnızca okuma)
        g.MapPost("/incoming/pdfs", async (WebInvoiceService.IncomingPdfBatchRequest req, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.IncomingPdfBatchAsync(req, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-pdf-batch");
        g.MapPost("/incoming/purchase-preview", async (IncomingPurchaseDraft d, HttpContext ctx, IncomingPurchaseService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(d, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/incoming/purchase", async (IncomingPurchaseDraft d, HttpContext ctx, IncomingPurchaseService svc, CancellationToken ct) =>
            Results.Json(await svc.ProcessAsync(d, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");

        // Rapor + Zirve Excel dökümü (salt okunur)
        g.MapGet("/reports/invoices", async (string? from, string? to, string? kind, HttpContext ctx, InvoiceReportService svc, CancellationToken ct) =>
            await WebSetup.ReportList(from, to, kind, AuditUser(ctx), ClientIp(ctx), svc, ct)).RequireRateLimiting("gateway-ai");
        g.MapGet("/reports/invoices/zirve", async (string? from, string? to, string? kind, HttpContext ctx, InvoiceReportService svc, CancellationToken ct) =>
            await WebSetup.ReportZirve(from, to, kind, AuditUser(ctx), ClientIp(ctx), svc, ct)).RequireRateLimiting("gateway-ai");

        // Periyodik faturalar (web arayüzüyle aynı servis; entegrasyonun kendi deposu, WOLVOX'a yazmaz)
        g.MapGet("/recurring", (RecurringService svc) => Results.Json(svc.List()));
        g.MapGet("/recurring/summary", (RecurringService svc) => Results.Json(svc.Summary()));
        g.MapPost("/recurring", async (RecurringInput i, HttpContext ctx, RecurringService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateAsync(i, AuditUser(ctx), ClientIp(ctx), ct)));
        g.MapPost("/recurring/{id}", async (string id, RecurringInput i, HttpContext ctx, RecurringService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateAsync(id, i, AuditUser(ctx), ClientIp(ctx), ct)));
        g.MapPost("/recurring/{id}/delete", (string id, HttpContext ctx, RecurringService svc) =>
            Results.Json(svc.Delete(id, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/recurring/{id}/skip", (string id, HttpContext ctx, RecurringService svc) =>
            Results.Json(svc.Skip(id, AuditUser(ctx), ClientIp(ctx))));

        // Stok sayımı (web arayüzüyle aynı servis; WOLVOX salt okunur, stok güncelleme YOK)
        g.MapGet("/stockcount/depots", async (StockCountService svc, CancellationToken ct) => Results.Json(await svc.DepotsAsync(ct)));
        g.MapGet("/stockcount", (StockCountService svc) => Results.Json(svc.List()));
        g.MapPost("/stockcount", async (StockCountCreateInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateAsync(i, AuditUser(ctx), ClientIp(ctx), ct)));
        g.MapGet("/stockcount/{id}", (string id, StockCountService svc) => Results.Json(svc.Get(id)));
        g.MapGet("/stockcount/{id}/export", (string id, HttpContext ctx, StockCountService svc) => WebSetup.StockCountExcel(svc, id, AuditUser(ctx), ClientIp(ctx)))
            .RequireRateLimiting("gateway-ai");
        g.MapPost("/stockcount/{id}/import", async (string id, StockCountImportInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.ImportAsync(id, i, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/stockcount/{id}/scan", async (string id, StockCountScanInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.ScanAsync(id, i, AuditUser(ctx), ClientIp(ctx), ct)));
        g.MapPost("/stockcount/{id}/items/{stockId:long}", (string id, long stockId, StockCountQuantityInput i, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.SetQuantity(id, stockId, i, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/stockcount/{id}/items/{stockId:long}/delete", (string id, long stockId, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.Remove(id, stockId, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/stockcount/{id}/commit", async (string id, StockCountCommitInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.CommitAsync(id, i, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/stockcount/{id}/reverse", async (string id, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.ReverseAsync(id, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/stockcount/{id}/cancel", (string id, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.Cancel(id, AuditUser(ctx), ClientIp(ctx))));
        g.MapGet("/stockcount/deleted", (StockCountService svc) => Results.Json(svc.ListDeleted()));
        g.MapPost("/stockcount/{id}/delete", (string id, HttpContext ctx, StockCountService svc) => Results.Json(svc.Delete(id, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/stockcount/{id}/restore", (string id, HttpContext ctx, StockCountService svc) => Results.Json(svc.Restore(id, AuditUser(ctx), ClientIp(ctx))));
        g.MapGet("/stockcount/find", async (string? q, StockLookupService svc, CancellationToken ct) => Results.Json(await svc.FindAsync(q, ct)));
        g.MapGet("/stockcount/find/{id:long}", async (long id, StockLookupService svc, CancellationToken ct) => Results.Json(await svc.DetailAsync(id, ct)));
        g.MapGet("/stockcount/{id}/preview", async (string id, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(id, ct)));

        // Sipariş / teklif (web arayüzüyle aynı servis; WOLVOX'a yazmaz)
        g.MapGet("/documents", (string? type, string? status, string? q, DocumentService svc) => Results.Json(svc.List(type, status, q)));
        g.MapGet("/documents/price", async (string? type, string? code, PriceLookupService svc, CancellationToken ct) =>
            DocumentService.IsKnownType(type) ? Results.Json(await svc.LookupAsync(code, ct)) : Results.Json(DocumentService.BadPriceType(), statusCode: 400));
        g.MapGet("/documents/{id}", (string id, DocumentService svc) => Results.Json(svc.Get(id)));
        g.MapGet("/documents/{id}/pdf", async (string id, HttpContext ctx, DocumentPdfService svc, CancellationToken ct) =>
            WebSetup.PdfResponse(await svc.BuildAsync(id, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/documents", async (DocumentInputDto i, HttpContext ctx, DocumentService svc, CancellationToken ct) =>
            Results.Json(await svc.SaveAsync(i, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/documents/{id}/status", (string id, DocumentStatusDto i, HttpContext ctx, DocumentService svc) =>
            Results.Json(svc.SetStatus(id, i, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/documents/{id}/to-order", (string id, HttpContext ctx, DocumentService svc) =>
            Results.Json(svc.ToOrder(id, AuditUser(ctx), ClientIp(ctx))));

        // Üretim modülü (web arayüzüyle aynı servis; WOLVOX'a yazmaz)
        ShopFloorEndpoints.Map(g, AuditUser, ClientIp, rb => rb);
        ProductionEndpoints.Map(g, AuditUser, ClientIp, rb => rb);
        DespatchEndpoints.Map(g, AuditUser, ClientIp, _ => { });

        // Banka modülü (Faz 1; web arayüzüyle aynı servis; WOLVOX'a yazmaz)
        g.MapGet("/bank", (BankService svc) => Results.Json(svc.Info()));
        g.MapPost("/bank/import", (BankImportDto i, HttpContext ctx, BankService svc) =>
            Results.Json(svc.Import(i, AuditUser(ctx), ClientIp(ctx)))).RequireRateLimiting("gateway-ai");
        g.MapPost("/bank/{id}/assign", async (string id, BankAssignDto i, HttpContext ctx, BankService svc, CancellationToken ct) =>
            Results.Json(await svc.AssignAsync(id, i, AuditUser(ctx), ClientIp(ctx), ct)));
        g.MapPost("/bank/{id}/skip", (string id, BankNoteDto i, HttpContext ctx, BankService svc) =>
            Results.Json(svc.Skip(id, i, AuditUser(ctx), ClientIp(ctx))));
        g.MapGet("/bank/accounts", async (BankService svc, CancellationToken ct) => Results.Json(await svc.AccountsAsync(ct)));
        g.MapPost("/bank/accounts/map", async (BankAccountMapDto i, HttpContext ctx, BankService svc, CancellationToken ct) =>
            Results.Json(await svc.MapAccountAsync(i, AuditUser(ctx), ClientIp(ctx), ct)));
        g.MapPost("/bank/{id}/post", async (string id, BankPostDto i, HttpContext ctx, BankService svc, CancellationToken ct) =>
            Results.Json(await svc.PostAsync(id, i, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/bank/clear", (HttpContext ctx, BankService svc) => Results.Json(svc.ClearUnmatched(AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/bank/{id}/reset", (string id, HttpContext ctx, BankService svc) =>
            Results.Json(svc.Reset(id, AuditUser(ctx), ClientIp(ctx))));

        // Cari tahsilat / tediye (web arayüzüyle aynı servis; yazım WriteGuard + WOLVOX_ALLOW_COLLECTION_WRITE)
        g.MapGet("/collections", (CollectionService svc) => Results.Json(svc.Info()));
        g.MapPost("/collections/preview", async (CollectionInputDto i, HttpContext ctx, CollectionService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(i, AuditUser(ctx), ct)));
        g.MapPost("/collections/{id}/delete", async (string id, HttpContext ctx, CollectionService svc, CancellationToken ct) =>
            Results.Json(await svc.DeleteAsync(id, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/collections", async (CollectionInputDto i, HttpContext ctx, CollectionService svc, CancellationToken ct) =>
            Results.Json(await svc.CommitAsync(i, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");

        // Şirket bilgileri (belge çıktısındaki firma bloğu + logo): şirket başına; yetki PHP Ayarlar sayfasında (yönetici + şifre)
        g.MapGet("/settings/company-profile", (CompanyProfileService svc) => Results.Json(svc.Get()));
        g.MapPost("/settings/company-profile", (CompanyProfileInput i, HttpContext ctx, CompanyProfileService svc) =>
            Results.Json(svc.Save(i, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/settings/company-profile/logo", (CompanyLogoInput i, HttpContext ctx, CompanyProfileService svc) =>
            Results.Json(svc.SetLogo(i, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/settings/company-profile/logo/delete", (HttpContext ctx, CompanyProfileService svc) =>
            Results.Json(svc.ClearLogo(AuditUser(ctx), ClientIp(ctx))));

        // Modül Ayarları: şirket başına aktif / pasif; yetki (yönetici + şifre) PHP Ayarlar sayfasında doğrulanır, geçit yalnızca PHP'yi tanır
        g.MapGet("/settings/modules", (ModuleService svc) => Results.Json(svc.List()));
        g.MapPost("/settings/modules", (ModuleSaveInput i, HttpContext ctx, ModuleService svc) =>
            Results.Json(svc.Save(i, AuditUser(ctx), ClientIp(ctx))));

        // Mali müşavir (GİB) ayarı: şirket başına; parola şifreli saklanır ve hiçbir yanıtta dönmez (yalnızca PHP Ayarlar sayfası kullanır)
        g.MapGet("/settings/accountant", (AccountantService svc) => Results.Json(svc.Get()));
        g.MapPost("/settings/accountant", (AccountantInput i, HttpContext ctx, AccountantService svc) =>
            Results.Json(svc.Save(i, AuditUser(ctx), ClientIp(ctx))));
        g.MapPost("/settings/accountant/delete", (HttpContext ctx, AccountantService svc) =>
            Results.Json(svc.Delete(AuditUser(ctx), ClientIp(ctx))));

        // Cari ekle / Stok ekle (web arayüzüyle aynı servis; kayıt WriteGuard + WOLVOX_ALLOW_CARD_WRITE)
        g.MapPost("/cards/customers/preview", async (CustomerCardRequest r, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewCustomerAsync(r, ct)));
        g.MapPost("/cards/customers", async (CustomerCardRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateCustomerAsync(r, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapPost("/cards/stocks/preview", async (StockCardRequest r, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewStockAsync(r, ct)));
        g.MapPost("/cards/stocks", async (StockCardRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateStockAsync(r, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapGet("/cards/customers/{id:long}", async (long id, WebCardService svc, CancellationToken ct) => Results.Json(await svc.GetCustomerAsync(id, ct)));
        g.MapPost("/cards/customers/{id:long}/update", async (long id, CustomerEditRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateCustomerAsync(id, r, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
        g.MapGet("/cards/customers/{id:long}/status", async (long id, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.GetCustomerStatusAsync(id, ct)));
        g.MapPost("/cards/customers/{id:long}/status", async (long id, CustomerStatusRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            r.Active is { } active ? Results.Json(await svc.SetCustomerActiveAsync(id, active, AuditUser(ctx), ClientIp(ctx), ct))
                : Results.BadRequest(new { error_code = "VALIDATION_ERROR", errors = new[] { "active: zorunlu" } }));
        g.MapGet("/cards/stocks/{id:long}", async (long id, WebCardService svc, CancellationToken ct) => Results.Json(await svc.GetStockAsync(id, ct)));
        g.MapPost("/cards/stocks/{id:long}/update", async (long id, StockCardRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateStockAsync(id, r, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
    }

    private static string AuditUser(HttpContext ctx) => AuditPrefix + WebUser(ctx);

    /// <summary>Her istek bir PHP kullanıcısı adına olmalı (işlem kaydı ve kullanıcı başına sınır).</summary>
    private static async ValueTask<object?> RequireUser(EndpointFilterInvocationContext c, EndpointFilterDelegate next) =>
        WebUser(c.HttpContext) is null
            ? Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { $"{UserHeader} başlığı eksik ya da geçersiz." } }, statusCode: 400)
            : await next(c);

    private static ILogger Log(HttpContext ctx) =>
        ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Wolvox.Invoice.Api.Gateway");
}
