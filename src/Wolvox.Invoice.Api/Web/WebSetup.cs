using System.Security.Claims;
using System.Security.Cryptography.X509Certificates;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.HttpOverrides;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Web arayüzü: kayıt (DI + Kestrel), ara katmanlar ve /web/api uçları.
/// Güvenlik: ayrı port, HTTPS, çerez oturumu (__Host-, HttpOnly, Secure, SameSite=Strict, kayan 30 dk + 12 saat üst sınır),
/// her istekte kullanıcı/damga kontrolü, CSRF (X-CSRF-TOKEN), giriş deneme sınırı (IP) + hesap kilidi, güvenlik başlıkları (CSP).
/// </summary>
public static class WebSetup
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    public static void AddWolvoxWeb(this WebApplicationBuilder builder, WebOptions web, IReadOnlyDictionary<string, string> env, string root)
    {
        var s = builder.Services;
        s.AddSingleton(web);
        s.AddSingleton(_ => WebUserStore.OpenFile(web.UsersDbPath));
        s.AddSingleton(sp => new WolvoxDirectory(sp.GetRequiredService<WolvoxReadOnlyDb>()));
        var ai = AiOptions.FromEnv(env);
        s.AddSingleton(ai);
        s.AddHttpClient<AiInvoiceParser>(c => c.Timeout = ai.Timeout + TimeSpan.FromSeconds(5));
        s.AddScoped<WebInvoiceService>();

        // Oturum çerezleri yeniden başlatmada geçerli kalsın: anahtarlar data/keys (git dışı), Windows'ta DPAPI ile şifreli
        var dp = s.AddDataProtection().SetApplicationName("WolvoxInvoiceWeb")
            .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(root, "data", "keys")));
        if (OperatingSystem.IsWindows()) dp.ProtectKeysWithDpapi();

        // HTTPS / vekil: __Host- önekli Secure çerez. Yalnızca localhost'a düz HTTP (yerel geliştirme): öneksiz, SameAsRequest.
        var secure = web.LocalDevelopmentHttp ? CookieSecurePolicy.SameAsRequest : CookieSecurePolicy.Always;
        var prefix = web.LocalDevelopmentHttp ? "" : "__Host-";
        s.AddAuthentication(Scheme).AddCookie(o =>
        {
            o.Cookie.Name = prefix + "wolvox";
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = TimeSpan.FromMinutes(web.SessionMinutes);
            o.SlidingExpiration = true;
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; };
            o.Events.OnValidatePrincipal = async ctx =>
            {
                // Kullanıcı pasifleşti / şifre ya da 2FA değişti (damga) / 12 saat doldu → oturum düşer
                var users = ctx.HttpContext.RequestServices.GetRequiredService<WebUserStore>();
                var p = ctx.Principal!;
                var user = long.TryParse(p.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? users.FindById(id) : null;
                var loginAt = long.TryParse(p.FindFirstValue("login_at"), out var t) ? DateTimeOffset.FromUnixTimeSeconds(t) : DateTimeOffset.MinValue;
                if (user is null || !user.Active || user.SecurityStamp != p.FindFirstValue("stamp")
                    || DateTimeOffset.UtcNow - loginAt > WebOptions.AbsoluteSessionLimit)
                {
                    ctx.RejectPrincipal();
                    await ctx.HttpContext.SignOutAsync(Scheme);
                }
            };
        });
        s.AddAuthorization();
        s.AddAntiforgery(o =>
        {
            o.HeaderName = "X-CSRF-TOKEN";
            o.Cookie.Name = prefix + "wolvox-csrf";
            o.Cookie.SecurePolicy = secure;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.HttpOnly = true;
        });
        s.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5), QueueLimit = 0 }));
            o.AddPolicy("ai", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("web", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        WebCertificate.Loaded? tls = null;
        if (web.UsesHttps)
        {
            tls = WebCertificate.Load(web.CertPath!, web.CertKeyPath, web.CertPassword, web.CertChainPath, DateTime.Now);
            builder.WebHost.ConfigureKestrel(k => k.ConfigureHttpsDefaults(h =>
            {
                h.ServerCertificate = tls.Certificate;
                if (tls.Chain.Count > 0) h.ServerCertificateChain = tls.Chain;   // ara sertifikalar (Let's Encrypt ca_bundle)
            }));
        }
        s.AddSingleton(new WebTls(tls));
        builder.WebHost.ConfigureKestrel(k => k.AddServerHeader = false);
    }

    /// <summary>Port ayrımı + web ara katmanları. API anahtarı ara katmanından ÖNCE çağrılır.</summary>
    public static void UseWolvoxWeb(this WebApplication app, WebOptions web)
    {
        var webPorts = web.Enabled ? web.Ports.ToHashSet() : new HashSet<int>();
        if (web.Enabled && web.BehindProxy)
        {
            // Vekil aynı makinede (localhost); yalnızca ondan gelen X-Forwarded-* başlıklarına güvenilir (varsayılan KnownProxies: loopback)
            app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
        }

        // Port ayrımı: /api/* yalnızca API portunda, arayüz yalnızca web portunda (Host başlığına değil yerel porta bakılır)
        app.Use(async (ctx, next) =>
        {
            var onWebPort = webPorts.Contains(ctx.Connection.LocalPort);
            var apiPath = ctx.Request.Path.StartsWithSegments("/api");
            if (onWebPort == apiPath)
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (onWebPort)
            {
                ctx.Response.OnStarting(() =>
                {
                    var h = ctx.Response.Headers;
                    h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
                                                   "connect-src 'self'; font-src 'self'; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
                    h["X-Content-Type-Options"] = "nosniff";
                    h["X-Frame-Options"] = "DENY";
                    h["Referrer-Policy"] = "no-referrer";
                    h["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=()";
                    h["Cross-Origin-Opener-Policy"] = "same-origin";
                    if (ctx.Request.IsHttps) h["Strict-Transport-Security"] = "max-age=31536000";
                    if (ctx.Request.Path.StartsWithSegments("/web/api")) h["Cache-Control"] = "no-store";
                    return Task.CompletedTask;
                });
            }
            await next();
        });

        if (!web.Enabled) return;
        if (app.Services.GetRequiredService<WebTls>().Certificate is { } tls)
        {
            var days = tls.DaysLeft(DateTime.Now);
            if (days < WebCertificate.WarnDaysBeforeExpiry)
                app.Logger.LogWarning("Web sertifikası {Subject} {Days} gün sonra ({NotAfter:dd.MM.yyyy}) doluyor; yenileyin.", tls.Subject, days, tls.NotAfter);
            else
                app.Logger.LogInformation("Web sertifikası {Subject}, bitiş {NotAfter:dd.MM.yyyy} ({Days} gün), ara sertifika {Chain}.",
                    tls.Subject, tls.NotAfter, days, tls.Chain.Count);
        }
        app.UseDefaultFiles();
        // Güncellemeden sonra eski arayüz kalmasın: tarayıcı her seferinde ETag ile doğrular (değişmediyse 304)
        app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
        app.UseRateLimiter();
        app.UseAuthentication();
        app.UseAuthorization();
    }

    public static void MapWolvoxWeb(this WebApplication app, WebOptions web)
    {
        if (!web.Enabled) return;
        var g = app.MapGroup("/web/api").RequireRateLimiting("web");

        g.MapGet("/csrf", (HttpContext ctx, IAntiforgery af) => Results.Json(new { token = af.GetAndStoreTokens(ctx).RequestToken }));

        g.MapPost("/login", async (LoginBody b, HttpContext ctx, WebUserStore users) =>
        {
            var username = (b.Username ?? "").Trim();
            var user = users.Login(username, b.Password ?? "", b.Code, web.RequireTotp, DateTimeOffset.Now, out var reason);
            users.Audit(username.Length > 64 ? username[..64] : username, "login", reason, ip: Ip(ctx));
            if (user is null)
                return Results.Json(new
                {
                    error_code = "LOGIN_FAILED",
                    errors = new[] { "Giriş başarısız: kullanıcı adı, şifre veya doğrulama kodu hatalı ya da hesap geçici olarak kilitli." },
                }, statusCode: StatusCodes.Status401Unauthorized);
            var claims = new[]
            {
                new Claim(ClaimTypes.NameIdentifier, user.Id.ToString()),
                new Claim(ClaimTypes.Name, user.Username),
                new Claim("stamp", user.SecurityStamp),
                new Claim("login_at", DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString()),
            };
            await ctx.SignInAsync(Scheme, new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme)), new AuthenticationProperties { IsPersistent = false });
            return Results.Json(new { username = user.Username, display_name = user.DisplayName });
        }).RequireRateLimiting("login").AddEndpointFilter(Csrf);

        var auth = g.MapGroup("").RequireAuthorization();

        auth.MapPost("/logout", async (HttpContext ctx, WebUserStore users) =>
        {
            users.Audit(ctx.User.Identity?.Name, "logout", "OK", ip: Ip(ctx));
            await ctx.SignOutAsync(Scheme);
            return Results.Ok();
        }).AddEndpointFilter(Csrf);

        auth.MapGet("/me", (HttpContext ctx, WebUserStore users, WebInvoiceService svc, IntegrationOptions o, IReadOnlyDictionary<string, string> env, WebTls tls) =>
        {
            var user = users.Find(ctx.User.Identity!.Name!);
            var days = tls.Certificate?.DaysLeft(DateTime.Now);
            return Results.Json(new
            {
                username = user?.Username, display_name = user?.DisplayName,
                target = env.GetValueOrDefault("WOLVOX_API_TARGET", "test"),
                dry_run = o.DryRun, write_allowed = o.AllowDirectDbWrite, e_belge = o.EBelge, ai = svc.AiConfigured,
                vat_rates = o.AllowedVatRates, max_backdate_days = WebInvoiceService.MaxBackdateDays,
                today = DateOnly.FromDateTime(DateTime.Now),
                cert_days_left = days is < WebCertificate.WarnDaysBeforeExpiry ? days : null,   // yalnızca yenileme yaklaşınca
            });
        });

        auth.MapGet("/customers", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchCustomersAsync(q, ct)));

        auth.MapGet("/stocks", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchStocksAsync(q, ct)));

        auth.MapGet("/rate", async (WebInvoiceService svc, CancellationToken ct) => Results.Json(await svc.RateAsync(ct)));

        auth.MapPost("/parse", async (WebMessage b, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
        {
            var msg = b.Message?.Trim() ?? "";
            if (msg.Length == 0 || msg.Length > AiInvoiceParser.MaxMessageLength)
                return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { $"Mesaj 1-{AiInvoiceParser.MaxMessageLength} karakter olmalı." } }, statusCode: 400);
            try { return Results.Json(await svc.ParseAsync(msg, ctx.User.Identity!.Name!, Ip(ctx), ct)); }
            catch (AiUnavailableException ex) { return Results.Json(new { error_code = "AI_UNAVAILABLE", errors = new[] { ex.Message } }, statusCode: 503); }
        }).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        auth.MapPost("/preview", async (WebInvoiceDraft d, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(d, ct))).AddEndpointFilter(Csrf);

        auth.MapPost("/invoices", async (WebInvoiceDraft d, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SubmitAsync(d, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);

        auth.MapGet("/invoices/recent", (WebInvoiceService svc) => Results.Json(svc.Recent(20)));
    }

    /// <summary>Yüklü web sertifikası (HTTPS değilse null).</summary>
    public sealed record WebTls(WebCertificate.Loaded? Certificate);

    public sealed class LoginBody
    {
        public string? Username { get; set; }
        public string? Password { get; set; }
        public string? Code { get; set; }
    }

    private static async ValueTask<object?> Csrf(EndpointFilterInvocationContext c, EndpointFilterDelegate next)
    {
        var af = c.HttpContext.RequestServices.GetRequiredService<IAntiforgery>();
        try { await af.ValidateRequestAsync(c.HttpContext); }
        catch (AntiforgeryValidationException)
        {
            return Results.Json(new { error_code = "CSRF", errors = new[] { "Oturum doğrulama belirteci geçersiz; sayfayı yenileyin." } }, statusCode: 400);
        }
        return await next(c);
    }

    private static string? Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString();
}
