using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>
/// Panel kapısı (Uzaktan Destek paneli): ayrı port, ayrı anahtar. Dışarıya yalnız tünelle açılır.
///   - PARTNER_ENABLED (varsayılan false), PARTNER_URLS (varsayılan http://localhost:9092; yalnız localhost),
///   - PARTNER_API_KEY: en az 32 karakter, API_KEY ve GATEWAY_API_KEY'den farklı,
///   - PARTNER_COMPANY: panelin varsayılan şirketi (boşsa servisin varsayılan şirketi),
///   - PARTNER_COMPANIES: panelin gönderimde seçebileceği şirketler (ör. 001,007). Boşsa panel şirket seçemez.
///   - Satış kapısı (/partner/v1/sales, docs/satis-kapisi.md): PARTNER_SALES_KEY_&lt;KAYNAK&gt; (kaynak başına ayrı anahtar, ör.
///     PARTNER_SALES_KEY_MYP) ve PARTNER_SALES_COMPANIES (satış alan şirketler). Yalnız satış anahtarı varsa PARTNER_API_KEY gerekmez.
/// Bu porttan yalnızca /partner/* hizmet verir; panel onaylayamaz, silemez.
/// </summary>
public sealed record PartnerOptions(bool Enabled, IReadOnlyList<string> Urls, string? Key, string? Company)
{
    public const int MinKeyLength = 32;
    public const string KeyHeader = "X-Partner-Key";
    public const string SentAtHeader = "X-Sent-At";
    public const int RequestsPerMinute = 60;
    public const int MaxBodyBytes = 1024 * 1024;

    public static PartnerOptions Disabled { get; } = new(false, Array.Empty<string>(), null, null);

    public static PartnerOptions FromEnv(IReadOnlyDictionary<string, string> env) => new(
        env.GetValueOrDefault("PARTNER_ENABLED")?.Trim().ToLowerInvariant() is "true" or "1",
        WebOptions.SplitUrls(env.GetValueOrDefault("PARTNER_URLS") is { Length: > 0 } u ? u : "http://localhost:9092"),
        env.GetValueOrDefault("PARTNER_API_KEY") is { Length: > 0 } k ? k : null,
        env.GetValueOrDefault("PARTNER_COMPANY")?.Trim() is { Length: > 0 } c ? c : null)
    {
        Companies = Codes(env, "PARTNER_COMPANIES"),
        CariCompanies = Codes(env, "PARTNER_CARI_COMPANIES"),
        CariLookupCompanies = Codes(env, "PARTNER_CARI_LOOKUP_COMPANIES"),
        CariLookupDailyLimit = int.TryParse(env.GetValueOrDefault("PARTNER_CARI_LOOKUP_DAILY_LIMIT"), out var daily) && daily > 0
            ? daily : CariLookupQuota.DefaultLimit,
        SalesKeys = SaleContract.Sources
            .Select(src => (src, key: env.GetValueOrDefault(SalesKeyPrefix + src)))
            .Where(x => !string.IsNullOrEmpty(x.key))
            .ToDictionary(x => x.src, x => x.key!, StringComparer.Ordinal),
        SalesCompanies = Codes(env, "PARTNER_SALES_COMPANIES"),
    };

    public const string SalesKeyPrefix = "PARTNER_SALES_KEY_";

    /// <summary>Satış kapısı anahtarları (kaynak → anahtar). Anahtar kaynağı belirler: MYP anahtarı yalnız MYP kaydı bırakabilir.</summary>
    public IReadOnlyDictionary<string, string> SalesKeys { get; init; } = new Dictionary<string, string>();

    /// <summary>PARTNER_SALES_COMPANIES: satış kaydı alan şirketler.</summary>
    public IReadOnlyList<string> SalesCompanies { get; init; } = Array.Empty<string>();

    public bool SalesEnabled => Enabled && SalesKeys.Count > 0 && SalesCompanies.Count > 0;

    /// <summary>Bu şirket satış kapısına açık mı.</summary>
    public bool AllowsSales(string code) => SalesEnabled && SalesCompanies.Contains(code, StringComparer.OrdinalIgnoreCase);

    private static IReadOnlyList<string> Codes(IReadOnlyDictionary<string, string> env, string key) =>
        (env.GetValueOrDefault(key) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(x => x.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();

    /// <summary>PARTNER_COMPANIES (büyük harf); boşsa panel yalnız varsayılan şirkete gönderir.</summary>
    public IReadOnlyList<string> Companies { get; init; } = Array.Empty<string>();

    /// <summary>PARTNER_CARI_COMPANIES (büyük harf); boşsa cari eşitleme ucu kapalı.</summary>
    public IReadOnlyList<string> CariCompanies { get; init; } = Array.Empty<string>();

    /// <summary>Panel bu şirketin cari listesini okuyabilir mi: cari listesinde VE panel gönderimine izinli.</summary>
    public bool AllowsCari(string code, string catalogDefault) =>
        CariCompanies.Contains(code, StringComparer.OrdinalIgnoreCase) && Allows(code, catalogDefault);

    /// <summary>PARTNER_CARI_LOOKUP_COMPANIES (büyük harf); boşsa numarayla cari sorgu ucu kapalı.</summary>
    public IReadOnlyList<string> CariLookupCompanies { get; init; } = Array.Empty<string>();

    /// <summary>PARTNER_CARI_LOOKUP_DAILY_LIMIT: son 24 saatte sorulabilecek farklı (şirket, numara) sayısı.</summary>
    public int CariLookupDailyLimit { get; init; } = CariLookupQuota.DefaultLimit;

    /// <summary>Panel bu şirkette numarayla cari sorabilir mi: sorgu listesinde VE panel gönderimine izinli.</summary>
    public bool AllowsCariLookup(string code, string catalogDefault) =>
        CariLookupCompanies.Contains(code, StringComparer.OrdinalIgnoreCase) && Allows(code, catalogDefault);

    /// <summary>"company" belirtilmeyen gönderimin şirketi.</summary>
    public string DefaultCompany(string catalogDefault) => Company?.ToUpperInvariant() ?? catalogDefault;

    /// <summary>Panel bu şirkete gönderebilir mi (varsayılan şirket her zaman izinli).</summary>
    public bool Allows(string code, string catalogDefault) => Enabled
        && (string.Equals(code, DefaultCompany(catalogDefault), StringComparison.OrdinalIgnoreCase)
            || Companies.Contains(code, StringComparer.OrdinalIgnoreCase));

    public IReadOnlyList<int> Ports => Urls.Select(u => WebOptions.ParseUrl(u).Port).Distinct().ToList();

    /// <summary>Güvensiz yapılandırmada açık hata (servis başlamaz).</summary>
    public void Validate(IEnumerable<string> apiUrls, WebOptions web, GatewayOptions gateway, string apiKey, CompanyCatalogView companies)
    {
        if (!Enabled) return;
        if (Urls.Count == 0) throw new InvalidOperationException("PARTNER_URLS boş.");
        // Yalnız satış kapısı kullanılıyorsa PARTNER_API_KEY gerekmez (o zaman /partner/v1/uzd ve /cari uçları 401 döner)
        if ((Key is null && SalesKeys.Count == 0) || (Key is not null && Key.Length < MinKeyLength))
            throw new InvalidOperationException($"PARTNER_API_KEY tanımlı değil veya çok kısa (en az {MinKeyLength} karakter).");
        if (Key is not null && (Key == apiKey || Key == gateway.Key))
            throw new InvalidOperationException("PARTNER_API_KEY, API_KEY ve GATEWAY_API_KEY'den farklı olmalı.");
        foreach (var (source, key) in SalesKeys)
        {
            if (key.Length < MinKeyLength)
                throw new InvalidOperationException($"{SalesKeyPrefix}{source} çok kısa (en az {MinKeyLength} karakter).");
            if (key == apiKey || key == gateway.Key || key == Key || SalesKeys.Any(o => o.Key != source && o.Value == key))
                throw new InvalidOperationException($"{SalesKeyPrefix}{source} diğer tüm anahtarlardan farklı olmalı.");
        }
        if (SalesKeys.Count > 0 && SalesCompanies.Count == 0)
            throw new InvalidOperationException("Satış kapısı anahtarı var ama PARTNER_SALES_COMPANIES boş.");
        if (SalesKeys.Count == 0 && SalesCompanies.Count > 0)
            throw new InvalidOperationException($"PARTNER_SALES_COMPANIES tanımlı ama {SalesKeyPrefix}<KAYNAK> anahtarı yok.");
        foreach (var code in SalesCompanies.Where(code => !companies.Exists(code)))
            throw new InvalidOperationException($"PARTNER_SALES_COMPANIES bilinmeyen şirket: {code}");
        var taken = apiUrls.Select(u => WebOptions.ParseUrl(u).Port).ToHashSet();
        if (web.Enabled) taken.UnionWith(web.Ports);
        if (gateway.Enabled) taken.UnionWith(gateway.Ports);
        foreach (var url in Urls)
        {
            var (scheme, host, port) = WebOptions.ParseUrl(url);
            if (scheme != "http" || !WebOptions.IsLoopback(host))
                throw new InvalidOperationException($"PARTNER_URLS yalnızca http://localhost olabilir ({url}); dışarıya tünelle açılır.");
            if (taken.Contains(port))
                throw new InvalidOperationException($"PARTNER_URLS portu ({port}) başka bir kapıyla aynı olamaz.");
        }
        if (Company is not null && !companies.Exists(Company))
            throw new InvalidOperationException($"PARTNER_COMPANY bilinmiyor: {Company}");
    }

    public override string ToString() => !Enabled ? "kapalı"
        : $"{string.Join(";", Urls)}, şirket: {Company ?? "varsayılan"}, seçilebilir: {(Companies.Count == 0 ? "yok" : string.Join(",", Companies))}, "
          + $"cari eşitleme: {(CariCompanies.Count == 0 ? "kapalı" : string.Join(",", CariCompanies))}, "
          + $"cari sorgu: {(CariLookupCompanies.Count == 0 ? "kapalı" : $"{string.Join(",", CariLookupCompanies)} (günde {CariLookupDailyLimit} numara)")}, "
          + $"satış kapısı: {(SalesEnabled ? $"{string.Join(",", SalesKeys.Keys)} → {string.Join(",", SalesCompanies)}" : "kapalı")}";
}

/// <summary>Yapılandırma denetimi için şirket kodu sorgusu.</summary>
public sealed record CompanyCatalogView(Func<string, bool> Exists);

/// <summary>Basit sabit pencereli sınır (tek istemci: panel).</summary>
public sealed class PartnerRateLimit(int perMinute, Func<DateTimeOffset>? clock = null)
{
    private readonly object _gate = new();
    private DateTimeOffset _windowStart = DateTimeOffset.MinValue;
    private int _count;

    public bool Allow()
    {
        lock (_gate)
        {
            var now = clock?.Invoke() ?? DateTimeOffset.UtcNow;
            if (now - _windowStart >= TimeSpan.FromMinutes(1)) { _windowStart = now; _count = 0; }
            return ++_count <= perMinute;
        }
    }

    /// <summary>İçinde bulunulan dakikalık pencerenin bitmesine kalan saniye (en az 1).</summary>
    public int RetryAfterSeconds()
    {
        lock (_gate)
        {
            var left = _windowStart + TimeSpan.FromMinutes(1) - (clock?.Invoke() ?? DateTimeOffset.UtcNow);
            return Math.Max(1, (int)Math.Ceiling(left.TotalSeconds));
        }
    }
}

public sealed class UzdStatusRequest
{
    public List<string>? ExternalIds { get; set; }
    public bool Refresh { get; set; }
}

public sealed class UzdApproveRequest
{
    public string? ContentHash { get; set; }
    public bool ConfirmNotInWolvox { get; set; }

    /// <summary>Dolar takipli caride zorunlu: 1 $ = ? TL (fatura TL; WOLVOX'a alış = satış = bu kur).</summary>
    public decimal? ExchangeRate { get; set; }
}

public sealed class UzdRejectRequest
{
    public string? Reason { get; set; }
}

/// <summary>Cari bekleyen taslak için personelin tamamladığı cari bilgisi (vergi / TC numarası kayıttan gelir, formdan alınmaz).</summary>
public sealed class UzdCustomerForm
{
    public string? Name { get; set; }
    public string? TaxOffice { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
}

public sealed class UzdLinesRequest
{
    public string? ContentHash { get; set; }
    public List<UzdEditLine>? Lines { get; set; }
    public string? Reason { get; set; }
}

public static class PartnerSetup
{
    /// <summary>Panel portunda kimlik: anahtar (sabit zamanlı) ve hız sınırı. Reddedilirse yanıt yazılmıştır.</summary>
    public static async Task<bool> AuthorizeAsync(HttpContext ctx, PartnerOptions partner, PartnerRateLimit limit, PartnerRateLimit? salesLimit = null)
    {
        if (ctx.Request.Path.StartsWithSegments(SaleSetup.PartnerPrefix))
            return await SaleSetup.AuthorizeAsync(ctx, partner, salesLimit ?? limit);
        var given = Encoding.UTF8.GetBytes(ctx.Request.Headers[PartnerOptions.KeyHeader].ToString());
        if (given.Length == 0 || !CryptographicOperations.FixedTimeEquals(given, Encoding.UTF8.GetBytes(partner.Key ?? "")))
        {
            ctx.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger("Partner")
                .LogWarning("Panel kapısı: anahtar hatalı {Path}", ctx.Request.Path);
            ctx.Response.StatusCode = StatusCodes.Status401Unauthorized;
            await ctx.Response.WriteAsJsonAsync(new { error_code = "UNAUTHORIZED" });
            return false;
        }
        if (!limit.Allow())
        {
            ctx.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            ctx.Response.Headers.RetryAfter = limit.RetryAfterSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            await ctx.Response.WriteAsJsonAsync(new { error_code = UzdErrors.RateLimited });
            return false;
        }
        return true;
    }

    private static IResult Json(UzdResult r) => Results.Json(r.Body, statusCode: r.Status);

    private static IResult Bad(string code, string message, int status = 400) =>
        Results.Json(new { error_code = code, errors = new[] { message } }, statusCode: status);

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

    /// <summary>Panelin çağırdığı uçlar (/partner/v1/uzd).</summary>
    public static void MapPartner(this WebApplication app, PartnerOptions partner)
    {
        if (!partner.Enabled) return;
        var g = app.MapGroup("/partner/v1/uzd");

        // Cari listesi eşitlemesi (salt okunur). PARTNER_CARI_COMPANIES yoksa 404.
        app.MapPost("/partner/v1/cari/snapshot", async (HttpRequest http, CariSnapshotService cari, CancellationToken ct) =>
        {
            if (!cari.Enabled) return Results.NotFound();
            if (UzdContract.CheckSentAt(http.Headers[PartnerOptions.SentAtHeader].ToString(), DateTimeOffset.UtcNow) is { } late)
                return Bad(late.Code, late.Message);
            if (await ReadBodyAsync(http, ct) is not { } json) return Bad(ErrorCodes.ValidationError, "Gövde 1 MB'den büyük.");
            CariSnapshotRequest? body;
            try { body = JsonSerializer.Deserialize<CariSnapshotRequest>(json, InvoiceJson.Options); }
            catch (JsonException ex) { return Bad(ErrorCodes.ValidationError, $"JSON: {ex.Message.Split('\n')[0]}"); }
            return body is null ? Bad(ErrorCodes.ValidationError, "Boş gövde.") : Json(await cari.PageAsync(body, ct));
        });

        // Numarayla cari sorgusu (salt okunur). PARTNER_CARI_LOOKUP_COMPANIES yoksa 404.
        app.MapPost("/partner/v1/cari/lookup", async (HttpContext ctx, CariLookupService cari, CancellationToken ct) =>
        {
            IResult Reply(CariLookupResult r)
            {
                if (r.RetryAfterSeconds is { } seconds)
                    ctx.Response.Headers.RetryAfter = seconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
                return Json(r.Result);
            }
            if (!cari.Enabled) return Results.NotFound();
            if (cari.Throttle() is { } busy) return Reply(busy);
            if (UzdContract.CheckSentAt(ctx.Request.Headers[PartnerOptions.SentAtHeader].ToString(), DateTimeOffset.UtcNow) is { } late)
                return Bad(late.Code, late.Message);
            if (await ReadBodyAsync(ctx.Request, ct) is not { } json) return Bad(ErrorCodes.ValidationError, "Gövde 1 MB'den büyük.");
            CariLookupRequest? body;
            try { body = JsonSerializer.Deserialize<CariLookupRequest>(json, InvoiceJson.Options); }
            catch (JsonException) { return Bad(ErrorCodes.ValidationError, "JSON okunamadı: yalnız company (metin) ve numbers (metin listesi)."); }
            return body is null ? Bad(ErrorCodes.ValidationError, "Boş gövde.") : Reply(await cari.LookupAsync(body, ct));
        });

        // PARTNER_COMPANIES yoksa 404: panel "şirket seçimi yok" sayar ve company göndermez
        g.MapGet("/companies", (UzdHub hub) => hub.Selectable ? Results.Json(hub.Companies()) : Results.NotFound());

        g.MapPost("/invoices", async (HttpRequest http, UzdHub hub, CancellationToken ct) =>
        {
            if (UzdContract.CheckSentAt(http.Headers[PartnerOptions.SentAtHeader].ToString(), DateTimeOffset.UtcNow) is { } late)
                return Bad(late.Code, late.Message);
            if (await ReadBodyAsync(http, ct) is not { } json) return Bad(ErrorCodes.ValidationError, "Gövde 1 MB'den büyük.");
            var (request, error) = UzdContract.Parse(json);
            if (request is null) return Bad(ErrorCodes.ValidationError, error!);
            // İstemci bağlantıyı kesse de alım tamamlanır (yarım kayıt kalmasın)
            return Json(await hub.SubmitAsync(request, CancellationToken.None));
        });

        g.MapPost("/invoices/status", async (HttpRequest http, UzdHub hub, CancellationToken ct) =>
        {
            if (await ReadBodyAsync(http, ct) is not { } json) return Bad(ErrorCodes.ValidationError, "Gövde 1 MB'den büyük.");
            UzdStatusRequest? body;
            try { body = JsonSerializer.Deserialize<UzdStatusRequest>(json, InvoiceJson.Options); }
            catch (JsonException ex) { return Bad(ErrorCodes.ValidationError, $"JSON: {ex.Message.Split('\n')[0]}"); }
            return body is null ? Bad(ErrorCodes.ValidationError, "Boş gövde.") : Json(await hub.StatusAsync(body.ExternalIds, body.Refresh, ct));
        });
    }

    /// <summary>Mila'da onay / ret uçları: web arayüzü ve PHP geçidi aynı servisi çağırır (panel bu uçlara erişemez).</summary>
    public static void MapUzdStaff(IEndpointRouteBuilder b, Func<HttpContext, string> user, Func<HttpContext, string> auditUser,
        Func<HttpContext, string?> ip, Func<RouteHandlerBuilder, RouteHandlerBuilder> post)
    {
        b.MapGet("/uzd/summary", (UzdService svc) => Json(svc.Summary()));
        b.MapGet("/uzd/changes", async (UzdService svc, CancellationToken ct) => Json(await svc.ChangesAsync(ct)));
        b.MapGet("/uzd/invoices", async (int? limit, UzdService svc, CancellationToken ct) => Json(await svc.ListAsync(limit ?? 200, ct)));
        b.MapGet("/uzd/invoices/{externalId}", async (string externalId, UzdService svc, CancellationToken ct) =>
            Json(await svc.DetailAsync(externalId, ct)));
        post(b.MapPost("/uzd/invoices/{externalId}/approve",
            async (string externalId, UzdApproveRequest body, HttpContext ctx, UzdService svc, WebUserStore users) =>
            {
                // Yazım başladıktan sonra tarayıcı bağlantısı kopsa da tamamlanır
                var (result, status) = await svc.ApproveAsync(externalId, body.ContentHash, body.ConfirmNotInWolvox, body.ExchangeRate,
                    CancellationToken.None);
                users.Audit(auditUser(ctx), "invoice", status?.ToString() ?? $"HTTP_{result.Status}", externalId, ip(ctx));
                return Json(result);
            }));
        post(b.MapPost("/uzd/invoices/{externalId}/lines",
            async (string externalId, UzdLinesRequest body, HttpContext ctx, UzdService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.EditLinesAsync(externalId, body.ContentHash, body.Lines, body.Reason, user(ctx), ct);
                users.Audit(auditUser(ctx), "uzd_edit", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", externalId, ip(ctx));
                return Json(result);
            }));
        // Cari bekleyen taslak: personel eksikleri tamamlar -> cari WOLVOX'ta açılır (Cari ekle ile aynı kontroller ve izinler) -> taslak onaya düşer
        post(b.MapPost("/uzd/invoices/{externalId}/customer",
            async (string externalId, UzdCustomerForm body, HttpContext ctx, UzdService svc, WebCardService cards, WebUserStore users) =>
            {
                static IResult Refuse(string code, IEnumerable<string> errors, IEnumerable<string>? warnings = null) =>
                    Results.Json(new { error_code = code, errors, warnings = warnings ?? Array.Empty<string>() }, statusCode: 422);
                var (error, taxId, _) = svc.PendingCustomer(externalId);
                if (error is not null) return Json(error);
                var card = UzdContract.CardRequestFor(taxId, body.Name, body.TaxOffice, body.Address, body.City, body.District, body.Phone, body.Email);
                if (UzdContract.CharsetProblem(card) is { } charset) return Refuse(ErrorCodes.ValidationError, new[] { charset });

                // Yazım başladıktan sonra tarayıcı bağlantısı kopsa da tamamlanır (kart yarım kalmaz, taslak yeniden kontrol edilir)
                var made = await cards.CreateCustomerAsync(card, auditUser(ctx), ip(ctx), CancellationToken.None);
                users.Audit(auditUser(ctx), "uzd_customer", made.Written ? "CREATED" : made.ErrorCode ?? (made.DryRun ? "DRY_RUN" : "NOT_WRITTEN"),
                    externalId, ip(ctx));
                if (made.ErrorCode is not null) return Refuse(made.ErrorCode, made.Errors, made.Warnings);
                if (!made.Written)
                    return Results.Json(new { ok = true, dry_run = true, card_code = made.Code, warnings = made.Warnings });
                var again = await svc.RecheckAsync(externalId, CancellationToken.None);
                return Results.Json(new
                {
                    ok = true, dry_run = false, card_code = made.Code, warnings = made.Warnings,
                    invoice_status = again.Status, invoice = again.Body,
                });
            }));
        post(b.MapPost("/uzd/invoices/{externalId}/recheck",
            async (string externalId, HttpContext ctx, UzdService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.RecheckAsync(externalId, ct);
                users.Audit(auditUser(ctx), "uzd_recheck", result.Status is 200 or 202 ? "OK" : $"HTTP_{result.Status}", externalId, ip(ctx));
                return Json(result);
            }));
        post(b.MapPost("/uzd/invoices/{externalId}/reject",
            async (string externalId, UzdRejectRequest body, HttpContext ctx, UzdService svc, WebUserStore users, CancellationToken ct) =>
            {
                var result = await svc.RejectAsync(externalId, body.Reason, user(ctx), ct);
                users.Audit(auditUser(ctx), "uzd_reject", result.Status == 200 ? "OK" : $"HTTP_{result.Status}", externalId, ip(ctx));
                return Json(result);
            }));
    }
}
