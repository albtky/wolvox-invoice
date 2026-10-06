using System.Net;
using System.Security.Cryptography;
using System.Text;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// PHP geçidi uçları (/gateway/v1). Web arayüzüyle aynı iş mantığı (WebInvoiceService) ve aynı JSON; fark yalnızca kimlikte:
/// tarayıcı oturumu yerine PHP sunucusunun anahtarı (X-Gateway-Key) + kaynak IP listesi. Kullanıcıyı PHP bildirir
/// (X-Web-User, X-Web-Client-Ip); işlem kaydına "php:&lt;kullanıcı&gt;" olarak yazılır. WOLVOX yazımı mevcut onay akışından
/// (WriteGuard, DRY_RUN, idempotency), yeni bir yazma yolu yoktur.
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
        var g = app.MapGroup("/gateway/v1").RequireRateLimiting("gateway").AddEndpointFilter(RequireUser);

        g.MapGet("/config", (IntegrationOptions o, IReadOnlyDictionary<string, string> env, WebInvoiceService svc) =>
            Results.Json(WebSetup.ClientConfig(o, env, svc)));

        g.MapGet("/customers", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchCustomersAsync(q, ct)));

        g.MapGet("/stocks", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchStocksAsync(q, ct)));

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

        g.MapGet("/invoices/recent", async (WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.RecentAsync(WebInvoiceService.RecentCount, ct)));

        g.MapGet("/invoices", async (string? from, string? to, WebInvoiceService svc, CancellationToken ct) =>
            await WebSetup.InvoiceList(from, to, svc, ct));

        // EDM'den fatura PDF'i (yalnızca okuma); kullanıcı başına sınır yapay zekâ ile aynı (her istek EDM oturumu açar)
        g.MapGet("/invoices/{externalId}/pdf", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            WebSetup.PdfResponse(await svc.PdfAsync(externalId, AuditUser(ctx), ClientIp(ctx), ct))).RequireRateLimiting("gateway-ai");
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
