using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

public sealed class SaleStatusRequest
{
    public List<string>? ExternalIds { get; set; }
}

public sealed class SaleCustomerChoice
{
    public string? Code { get; set; }
}

public sealed class SaleProductRequest
{
    public string? ProductCode { get; set; }
    public string? StockCode { get; set; }
}

/// <summary>
/// Satış kapısı (docs/satis-kapisi.md): ürünlerin (ör. Mila yönetim paneli, MYP) satış kayıtlarını bıraktığı uçlar. Panel kapısıyla aynı
/// port ve tünel; anahtar kaynak başına ayrıdır (PARTNER_SALES_KEY_&lt;KAYNAK&gt;). Ürün yalnız kayıt bırakır ve durum okur; onay, ret,
/// cari ve ürün eşlemesi Mila'da personeldedir.
/// </summary>
public static class SaleSetup
{
    public const string PartnerPrefix = "/partner/v1/sales";
    public const string SourceItem = "sale_source";
    public const string AdminsKey = "SALES_ADMINS";

    private static IResult Json(UzdResult r) => Results.Json(r.Body, statusCode: r.Status);

    private static IResult Fail(int status, string code, string message) => Json(SaleService.Error(status, code, message));

    /// <summary>Satış kapısında kimlik: anahtar hangi kaynağınsa istek o kaynaktır (sabit zamanlı karşılaştırma) + hız sınırı.</summary>
    public static async Task<bool> AuthorizeAsync(HttpContext ctx, PartnerOptions partner, PartnerRateLimit limit)
    {
        var given = Encoding.UTF8.GetBytes(ctx.Request.Headers[PartnerOptions.KeyHeader].ToString());
        string? source = null;
        if (given.Length > 0)
            foreach (var (src, key) in partner.SalesKeys)
                if (CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(key))) source = src;
        if (source is null || !partner.SalesEnabled)
        {
            ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Partner")
                .LogWarning("Satış kapısı: anahtar hatalı {Path}", ctx.Request.Path);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(SaleService.Error(401, SaleErrors.Unauthorized, "Anahtar geçersiz.").Body);
            return false;
        }
        if (!limit.Allow())
        {
            ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            ctx.Response.Headers.RetryAfter = limit.RetryAfterSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            await ctx.Response.WriteAsJsonAsync(SaleService.Error(429, UzdErrors.RateLimited, "İstek sınırı aşıldı.").Body);
            return false;
        }
        ctx.Items[SourceItem] = source;
        return true;
    }

    private static async Task<string?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        using var ms = new MemoryStream();
        var buffer = new byte[16 * 1024];
        int n;
        while ((n = await request.Body.ReadAsync(buffer, ct)) > 0)
        {
            if (ms.Length + n > PartnerOptions.MaxBodyBytes) return null;
            ms.Write(buffer, 0, n);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Ürünlerin çağırdığı uçlar: POST /partner/v1/sales ve /partner/v1/sales/status.</summary>
    public static void MapSales(this WebApplication app, PartnerOptions partner)
    {
        if (!partner.SalesEnabled) return;
        var g = app.MapGroup(PartnerPrefix);

        g.MapPost("", async (HttpContext ctx, SaleHub hub, CancellationToken ct) =>
        {
            if (UzdContract.CheckSentAt(ctx.Request.Headers[PartnerOptions.SentAtHeader].ToString(), DateTimeOffset.UtcNow) is { } late)
                return Fail(400, late.Code, late.Message);
            if (await ReadBodyAsync(ctx.Request, ct) is not { } json) return Fail(400, ErrorCodes.ValidationError, "Gövde 1 MB'den büyük.");
            var (request, error) = SaleContract.Parse(json);
            if (request is null) return Fail(400, ErrorCodes.ValidationError, error!);
            // İstemci bağlantıyı kesse de alım tamamlanır (yarım kayıt kalmasın)
            return Json(await hub.SubmitAsync(request, (string)ctx.Items[SourceItem]!, CancellationToken.None));
        });

        g.MapPost("/status", async (HttpContext ctx, SaleHub hub, CancellationToken ct) =>
        {
            if (UzdContract.CheckSentAt(ctx.Request.Headers[PartnerOptions.SentAtHeader].ToString(), DateTimeOffset.UtcNow) is { } late)
                return Fail(400, late.Code, late.Message);
            if (await ReadBodyAsync(ctx.Request, ct) is not { } json) return Fail(400, ErrorCodes.ValidationError, "Gövde 1 MB'den büyük.");
            SaleStatusRequest? body;
            try { body = JsonSerializer.Deserialize<SaleStatusRequest>(json, InvoiceJson.Options); }
            catch (JsonException ex) { return Fail(400, ErrorCodes.ValidationError, $"JSON: {ex.Message.Split('\n')[0]}"); }
            if (body is null) return Fail(400, ErrorCodes.ValidationError, "Boş gövde.");
            // Kaynak başka ürünün kayıtlarını okuyamaz
            var source = (string)ctx.Items[SourceItem]!;
            var ids = body.ExternalIds?.Where(i => i is not null && i.StartsWith(source + "-", StringComparison.Ordinal)).ToList();
            if (body.ExternalIds is { Count: > 0 } asked && ids!.Count == 0)
                return Json(new UzdResult(200, new { items = Array.Empty<object>() }));
            return Json(await hub.StatusAsync(body.ExternalIds is null ? null : ids, ct));
        });
    }

    /// <summary>Mila'da personel uçları (/sales/...): web arayüzü ve PHP geçidi aynı servisi çağırır. Ürün bu uçlara erişemez.</summary>
    public static void MapSaleStaff(IEndpointRouteBuilder b, Func<HttpContext, string> user, Func<HttpContext, string> auditUser,
        Func<HttpContext, string?> ip, Func<RouteHandlerBuilder, RouteHandlerBuilder> post)
    {
        b.MapGet("/sales/summary", (SaleService svc) => Json(svc.Summary()));
        b.MapGet("/sales/records", async (int? limit, SaleService svc, CancellationToken ct) => Json(await svc.ListAsync(limit ?? 200, ct)));
        b.MapGet("/sales/records/{id}", async (string id, SaleService svc, CancellationToken ct) => Json(await svc.DetailAsync(id, ct)));
        post(b.MapPost("/sales/records/{id}/approve",
            async (string id, UzdApproveRequest body, HttpContext ctx, SaleService svc, WebUserStore users) =>
            {
                // Yazım başladıktan sonra tarayıcı bağlantısı kopsa da tamamlanır
                var (result, status) = await svc.ApproveAsync(id, body.ContentHash, body.ConfirmNotInWolvox, body.ExchangeRate, CancellationToken.None);
                users.Audit(auditUser(ctx), "invoice", status?.ToString() ?? $"HTTP_{result.Status}", id, ip(ctx));
                return Json(result);
            }));
        post(b.MapPost("/sales/records/{id}/reject",
            async (string id, UzdRejectRequest body, HttpContext ctx, SaleService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.RejectAsync(id, body.Reason, user(ctx), ct);
                users.Audit(auditUser(ctx), "sat_reject", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", id, ip(ctx));
                return Json(result);
            }));
        post(b.MapPost("/sales/records/{id}/recheck",
            async (string id, HttpContext ctx, SaleService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.RecheckAsync(id, ct);
                users.Audit(auditUser(ctx), "sat_recheck", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", id, ip(ctx));
                return Json(result);
            }));
        post(b.MapPost("/sales/records/{id}/choose-customer",
            async (string id, SaleCustomerChoice body, HttpContext ctx, SaleService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.ChooseCustomerAsync(id, body.Code, user(ctx), ct);
                users.Audit(auditUser(ctx), "sat_customer_choose", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", id, ip(ctx));
                return Json(result);
            }));
        // Cari bekleyen kayıt: personel eksikleri tamamlar -> cari WOLVOX'ta açılır (Cari ekle ile aynı kontroller ve izinler) -> kayıt onaya düşer
        post(b.MapPost("/sales/records/{id}/customer",
            async (string id, UzdCustomerForm body, HttpContext ctx, SaleService svc, WebCardService cards, WebUserStore users, CancellationToken ct) =>
            {
                static IResult Refuse(string code, IEnumerable<string> errors, IEnumerable<string>? warnings = null) =>
                    Results.Json(new { error_code = code, errors, warnings = warnings ?? Array.Empty<string>() }, statusCode: 422);
                var (error, taxId, _) = svc.PendingCustomer(id);
                if (error is not null) return Json(error);
                if (await svc.NewCustomerBlockAsync(taxId, ct) is { } block) return Json(block);
                var card = UzdContract.CardRequestFor(taxId, body.Name, body.TaxOffice, body.Address, body.City, body.District, body.Phone, body.Email);
                if (UzdContract.CharsetProblem(card) is { } charset) return Refuse(ErrorCodes.ValidationError, new[] { charset });

                var made = await cards.CreateCustomerAsync(card, auditUser(ctx), ip(ctx), CancellationToken.None);
                users.Audit(auditUser(ctx), "sat_customer", made.Written ? "CREATED" : made.ErrorCode ?? (made.DryRun ? "DRY_RUN" : "NOT_WRITTEN"), id, ip(ctx));
                if (made.ErrorCode is not null) return Refuse(made.ErrorCode, made.Errors, made.Warnings);
                if (!made.Written) return Results.Json(new { ok = true, dry_run = true, card_code = made.Code, warnings = made.Warnings });
                var again = await svc.RecheckAsync(id, CancellationToken.None);
                return Results.Json(new
                {
                    ok = true, dry_run = false, card_code = made.Code, warnings = made.Warnings, record_status = again.Status, record = again.Body,
                });
            }));
        b.MapGet("/sales/products", (HttpContext ctx, SaleService svc) => Json(svc.Products(user(ctx))));
        post(b.MapPost("/sales/products",
            async (SaleProductRequest body, HttpContext ctx, SaleService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.SetProductAsync(body.ProductCode, body.StockCode, user(ctx), ct);
                users.Audit(auditUser(ctx), "sat_product_map", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", body.ProductCode?.Trim(), ip(ctx));
                return Json(result);
            }));
        post(b.MapPost("/sales/products/remove",
            (SaleProductRequest body, HttpContext ctx, SaleService svc, WebUserStore users) =>
            {
                var result = svc.RemoveProduct(body.ProductCode, user(ctx));
                users.Audit(auditUser(ctx), "sat_product_unmap", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", body.ProductCode?.Trim(), ip(ctx));
                return Json(result);
            }));
    }

    /// <summary>SALES_ADMINS: ürün eşlemesini değiştirebilen kullanıcı adları (virgülle).</summary>
    public static IReadOnlyCollection<string> Admins(IReadOnlyDictionary<string, string> env) =>
        (env.GetValueOrDefault(AdminsKey) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
