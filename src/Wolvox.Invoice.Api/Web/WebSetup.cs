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
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Recurring;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Web arayüzü: kayıt (DI + Kestrel), ara katmanlar ve /web/api uçları.
/// Güvenlik: ayrı port, HTTPS, çerez oturumu (__Host-, HttpOnly, Secure, SameSite=Strict, kayan 30 dk + 12 saat üst sınır),
/// her istekte kullanıcı/damga kontrolü, CSRF (X-CSRF-TOKEN), giriş deneme sınırı (IP) + hesap kilidi, güvenlik başlıkları (CSP).
/// </summary>
public static class WebSetup
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;

    /// <summary>Web arayüzü ve/veya PHP geçidi açıkken çağrılır. Ortak: iş mantığı, yapay zekâ, işlem kaydı, deneme sınırı, sertifika.</summary>
    public static void AddWolvoxWeb(this WebApplicationBuilder builder, WebOptions web, GatewayOptions gateway, IReadOnlyDictionary<string, string> env, string root)
    {
        var s = builder.Services;
        s.AddSingleton(web);
        s.AddSingleton(gateway);
        s.AddSingleton(_ => WebUserStore.OpenFile(web.UsersDbPath));   // geçitte yalnızca işlem kaydı (kullanıcılar PHP'de)
        s.AddSingleton(sp => new WolvoxDirectory(sp.GetRequiredService<WolvoxReadOnlyDb>()));
        var ai = AiOptions.FromEnv(env);
        s.AddSingleton(ai);
        s.AddHttpClient<AiInvoiceParser>(c => c.Timeout = ai.Timeout + TimeSpan.FromSeconds(5));
        s.AddHttpClient<AiLabelReader>(c => c.Timeout = ai.Timeout + TimeSpan.FromSeconds(5));
        s.AddScoped<WebInvoiceService>();
        s.AddScoped<IncomingPurchaseService>();
        s.AddScoped<RecurringService>();   // periyodik faturalar (plan + hatırlatma; WOLVOX'a yazmaz)
        s.AddScoped<StockCountService>();  // stok sayımı: oturum + barkod + önizleme (WOLVOX salt okunur; yazma yok)
        s.AddScoped<PriceLookupService>();  // fiyat gör: barkodla stok satış fiyatı 1 (salt okunur)
        s.AddScoped<StockLookupService>();  // Sayım → Stok ara: depo bazında adet + sayımlar (salt okunur)
        s.AddScoped<CompanyProfileService>();  // şirket profili + logo (belge çıktısı; şirket başına; hem WebSetup hem CompanyRuntime'a kayıtlı olmalı)
        s.AddSingleton<ICustomerContactReader, WolvoxCustomerContactReader>();   // cari kartından adres / iletişim (salt okunur)
        s.AddScoped<DocumentPdfService>();     // teklif / sipariş PDF'i (Yazdır + PDF İndir aynı dosya)
        s.AddScoped<ModuleService>();  // modül aktif / pasif ayarları + sunucu erişim koruması (şirket başına; hem WebSetup hem CompanyRuntime'a kayıtlı olmalı)
        s.AddScoped<ShopFloorService>();  // atölye (iş emri / operasyon / barkod) — hem WebSetup hem CompanyRuntime'a kayıtlı olmalı
        s.AddScoped<ProductionService>();  // üretim modülü (iş emri, malzeme, kalite, sevkiyat; WOLVOX'a yazmaz) — hem WebSetup hem CompanyRuntime'a kayıtlı olmalı
        s.AddScoped<DocumentService>();  // sipariş / teklif + faturaya aktarma (WOLVOX'a yazmaz; WebInvoiceService buna bağlı: her iki kayıtta olmalı)
        s.AddScoped<DespatchService>();  // e-İrsaliye (WOLVOX'a yazmaz) — hem WebSetup hem CompanyRuntime'a kayıtlı olmalı
        s.AddSingleton<IDespatchCatalog, WolvoxDespatchCatalog>();
        s.AddScoped<BankService>();  // banka modülü Faz 1: ekstre içeri alma + cariye eşleme (WOLVOX'a yazmaz)
        s.AddScoped<CollectionService>();  // cari tahsilat / tediye (kasa; TL + döviz): önizleme + WOLVOX'a işle (WOLVOX_ALLOW_COLLECTION_WRITE)
        s.AddScoped<AccountantService>();  // mali müşavir (GİB) ayarı: şirket başına, şifreli parola (yalnızca PHP Ayarlar sayfası, geçit)
        s.AddScoped<InvoiceReportService>();   // Rapor ekranı + Zirve Excel dökümü (salt okunur)   // gelen e-fatura → alış faturası önizlemesi (yazım yok)
        s.AddHttpClient(TcmbRates.ClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("KolayFatura/1.0 (+PRODOS)");
        });
        s.AddSingleton<TcmbRates>();   // TCMB gösterge kuru (önbellek tekil)
        s.AddHttpClient(IsbankRates.ClientName, c =>
        {
            c.Timeout = TimeSpan.FromSeconds(10);
            c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (compatible; KolayFatura/1.0; +PRODOS)");
        });
        s.AddSingleton<IsbankRates>();   // İş Bankası USD banka satış (bilgi + seçilebilir kur)
        s.AddSingleton(sp => new Wolvox.Invoice.Adapters.Wolvox.Write.CardWriteService(sp.GetRequiredService<WolvoxReadOnlyDb>()));
        s.AddSingleton<WebCardService>();   // tekil: kart yazım kilidi tüm isteklerde ortak
        s.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.AddPolicy("login", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 10, Window = TimeSpan.FromMinutes(5), QueueLimit = 0 }));
            o.AddPolicy("ai", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("web", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 300, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Geçit: PHP sunucusu tek IP; kullanıcı başına sınır PHP'nin bildirdiği kullanıcı adıyla
            o.AddPolicy("gateway", ctx => RateLimitPartition.GetFixedWindowLimiter(Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 1200, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("gateway-ai", ctx => RateLimitPartition.GetFixedWindowLimiter(GatewaySetup.WebUser(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 20, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            // Toplu gelen fatura PDF'i: istek başına en çok 10 PDF (tek EDM oturumu); dakikada 40 istek ≈ 400 PDF → 143 fatura ~15 istek
            o.AddPolicy("pdf-batch", ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.User.Identity?.Name ?? Ip(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 40, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy("gateway-pdf-batch", ctx => RateLimitPartition.GetFixedWindowLimiter(GatewaySetup.WebUser(ctx) ?? "?",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 40, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        WebCertificate.Loaded? tls = null;
        if ((web.Enabled && web.UsesHttps) || (gateway.Enabled && gateway.UsesHttps))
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
        if (!web.Enabled) return;

        // ---- Yalnızca .NET web arayüzü (tarayıcı oturumu) ----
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
            // Ekranın kendi kendine yaptığı yoklama (X-KF-Auto) işlemsizlik süresini uzatmaz
            o.Events.OnCheckSlidingExpiration = ctx =>
            {
                if (HttpMethods.IsGet(ctx.Request.Method) && (ctx.Request.Headers["X-KF-Auto"] == "1"
                        || ctx.Request.Path.StartsWithSegments("/web/api/uzd/changes")))
                    ctx.ShouldRenew = false;
                return Task.CompletedTask;
            };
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
    }

    /// <summary>
    /// Port ayrımı: /api/* yalnızca API portunda, /gateway/* yalnızca geçit portunda, arayüz yalnızca web portunda
    /// (Host başlığına değil yerel porta bakılır). Dahili yardımcı; testte de kullanılır.
    /// </summary>
    public static bool PathAllowedOnPort(int localPort, PathString path, ISet<int> webPorts, ISet<int> gatewayPorts,
        ISet<int>? partnerPorts = null) =>
        partnerPorts?.Contains(localPort) == true ? path.StartsWithSegments("/partner")
        : gatewayPorts.Contains(localPort) ? path.StartsWithSegments("/gateway")
        : webPorts.Contains(localPort) ? !path.StartsWithSegments("/api") && !path.StartsWithSegments("/gateway") && !path.StartsWithSegments("/partner")
        : path.StartsWithSegments("/api");

    /// <summary>Port ayrımı + web/geçit/panel ara katmanları. API anahtarı ara katmanından ÖNCE çağrılır.</summary>
    public static void UseWolvoxWeb(this WebApplication app, WebOptions web, GatewayOptions gateway, Partner.PartnerOptions? partner = null)
    {
        var webPorts = web.Enabled ? web.Ports.ToHashSet() : new HashSet<int>();
        var gatewayPorts = gateway.Enabled ? gateway.Ports.ToHashSet() : new HashSet<int>();
        var panel = partner ?? Partner.PartnerOptions.Disabled;
        var partnerPorts = panel.Enabled ? panel.Ports.ToHashSet() : new HashSet<int>();
        var partnerLimit = new Partner.PartnerRateLimit(Partner.PartnerOptions.RequestsPerMinute);
        var salesLimit = new Partner.PartnerRateLimit(Partner.PartnerOptions.RequestsPerMinute);   // satış kapısı ayrı sayılır
        if (web.Enabled && web.BehindProxy)
        {
            // Vekil aynı makinede (localhost); yalnızca ondan gelen X-Forwarded-* başlıklarına güvenilir (varsayılan KnownProxies: loopback)
            app.UseForwardedHeaders(new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto });
        }

        app.Use(async (ctx, next) =>
        {
            var port = ctx.Connection.LocalPort;
            if (!PathAllowedOnPort(port, ctx.Request.Path, webPorts, gatewayPorts, partnerPorts))
            {
                ctx.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (partnerPorts.Contains(port))
            {
                // Panel kapısı: anahtar + hız sınırı; uç noktalara ulaşmadan
                if (!await Partner.PartnerSetup.AuthorizeAsync(ctx, panel, partnerLimit, salesLimit)) return;
                ctx.Response.OnStarting(() =>
                {
                    ctx.Response.Headers["Cache-Control"] = "no-store";
                    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    return Task.CompletedTask;
                });
                await next();
                return;
            }
            if (gatewayPorts.Contains(port))
            {
                // Geçit: önce kaynak IP, sonra anahtar; ikisi de uç noktalara ve deneme sınırına ulaşmadan
                if (!await GatewaySetup.AuthorizeAsync(ctx, gateway)) return;
                ctx.Response.OnStarting(() =>
                {
                    ctx.Response.Headers["Cache-Control"] = "no-store";
                    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
                    return Task.CompletedTask;
                });
                await next();
                return;
            }
            var onWebPort = webPorts.Contains(port);
            if (onWebPort)
            {
                ctx.Response.OnStarting(() =>
                {
                    var h = ctx.Response.Headers;
                    h["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data:; " +
                                                   "connect-src 'self' https: wss:; font-src 'self'; frame-src blob: https://portal.edmbilisim.com.tr https://*.edmbilisim.com.tr; object-src 'none'; base-uri 'none'; form-action 'self'; frame-ancestors 'none'";
                    h["X-Content-Type-Options"] = "nosniff";
                    h["X-Frame-Options"] = "DENY";
                    h["Referrer-Policy"] = "no-referrer";
                    h["Permissions-Policy"] = "camera=(self), microphone=(self), geolocation=(), payment=()";
                    h["Cross-Origin-Opener-Policy"] = "same-origin";
                    if (ctx.Request.IsHttps) h["Strict-Transport-Security"] = "max-age=31536000";
                    if (ctx.Request.Path.StartsWithSegments("/web/api")) h["Cache-Control"] = "no-store";
                    return Task.CompletedTask;
                });
            }
            await next();
        });

        if (!web.Enabled && !gateway.Enabled) return;
        if (app.Services.GetRequiredService<WebTls>().Certificate is { } tls)
        {
            var days = tls.DaysLeft(DateTime.Now);
            if (days < WebCertificate.WarnDaysBeforeExpiry)
                app.Logger.LogWarning("Web sertifikası {Subject} {Days} gün sonra ({NotAfter:dd.MM.yyyy}) doluyor; yenileyin.", tls.Subject, days, tls.NotAfter);
            else
                app.Logger.LogInformation("Web sertifikası {Subject}, bitiş {NotAfter:dd.MM.yyyy} ({Days} gün), ara sertifika {Chain}.",
                    tls.Subject, tls.NotAfter, days, tls.Chain.Count);
        }
        if (web.Enabled)
        {
            app.UseDefaultFiles();
            // Güncellemeden sonra eski arayüz kalmasın: tarayıcı her seferinde ETag ile doğrular (değişmediyse 304)
            app.UseStaticFiles(new StaticFileOptions { OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache" });
        }
        app.UseRateLimiter();
        if (!web.Enabled) return;
        app.UseAuthentication();
        app.UseAuthorization();
    }

    /// <summary>Arayüzün ihtiyaç duyduğu çalışma ayarları (web /me ve geçit /config ortak).</summary>
    public static object ClientConfig(IntegrationOptions o, IReadOnlyDictionary<string, string> env, WebInvoiceService svc, WebCardService cards, ModuleService modules,
        Partner.UzdService uzd, Partner.SaleService sale) => new
    {
        target = env.GetValueOrDefault("WOLVOX_API_TARGET", "test"),
        company = new { code = env.GetValueOrDefault("COMPANY_CODE", ""), name = env.GetValueOrDefault("COMPANY_NAME", "") },
        dry_run = o.DryRun, write_allowed = o.AllowDirectDbWrite, e_belge = o.EBelge, ai = svc.AiConfigured,
        edm_upload = EdmUploadEnabled(o, env),
        uzd = uzd.PanelConnected,   // Uzaktan Destek sayfası yalnız panelin bağlı olduğu şirkette
        sales = sale.Enabled,       // Satış kapısı sayfası yalnız satış alan şirkette
        card_write = cards.WriteEnabled, card_write_flag = cards.CardWriteFlagOn,   // Cari ekle / Stok ekle
        stock_update = cards.StockUpdateEnabled, stock_update_flag = cards.StockUpdateFlagOn,   // Stok sayımından mevcut stok kartını düzenleme
        vat_rates = o.AllowedVatRates, max_backdate_days = WebInvoiceService.MaxBackdateDays,
        today = DateOnly.FromDateTime(DateTime.Now),
        modules = modules.Client(),   // modül durumları (menü / rota koruması; açılışta bir kez yüklenir)
    };

    /// <summary>Kesilen e-belge EDM'ye taslak olarak yüklenir mi (WOLVOX_EBELGE ve EDM_SEND_ENABLED açık): arayüzdeki aç/kapa anahtarı.</summary>
    public static bool EdmUploadEnabled(IntegrationOptions o, IReadOnlyDictionary<string, string> env) =>
        o.EBelge && bool.TryParse(env.GetValueOrDefault("EDM_SEND_ENABLED"), out var v) && v;

    public static void MapWolvoxWeb(this WebApplication app, WebOptions web)
    {
        if (!web.Enabled) return;
        var g = app.MapGroup("/web/api").RequireRateLimiting("web");

        // totp: giriş ekranında doğrulama kodu adımı gösterilsin mi (WEB_REQUIRE_2FA)
        g.MapGet("/csrf", (HttpContext ctx, IAntiforgery af) => Results.Json(new { token = af.GetAndStoreTokens(ctx).RequestToken, totp = web.RequireTotp }));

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

        var auth = g.MapGroup("").RequireAuthorization().AddEndpointFilter(ModuleGuard.Filter);   // pasif modülün uçları 423 MODULE_INACTIVE

        auth.MapPost("/logout", async (HttpContext ctx, WebUserStore users) =>
        {
            users.Audit(ctx.User.Identity?.Name, "logout", "OK", ip: Ip(ctx));
            await ctx.SignOutAsync(Scheme);
            return Results.Ok();
        }).AddEndpointFilter(Csrf);

        auth.MapGet("/me", (HttpContext ctx, WebUserStore users, WebInvoiceService svc, WebCardService cards, IntegrationOptions o,
            IReadOnlyDictionary<string, string> env, WebTls tls, ModuleService modules, Partner.UzdService uzd,
            Partner.SaleService sale) =>
        {
            var user = users.Find(ctx.User.Identity!.Name!);
            var days = tls.Certificate?.DaysLeft(DateTime.Now);
            return Results.Json(new
            {
                username = user?.Username, display_name = user?.DisplayName,
                target = env.GetValueOrDefault("WOLVOX_API_TARGET", "test"),
                company = new { code = env.GetValueOrDefault("COMPANY_CODE", ""), name = env.GetValueOrDefault("COMPANY_NAME", "") },
                dry_run = o.DryRun, write_allowed = o.AllowDirectDbWrite, e_belge = o.EBelge, ai = svc.AiConfigured,
                edm_upload = EdmUploadEnabled(o, env),
                uzd = uzd.PanelConnected,   // Uzaktan Destek sayfası yalnız panelin bağlı olduğu şirkette
                sales = sale.Enabled,       // Satış kapısı sayfası yalnız satış alan şirkette
                card_write = cards.WriteEnabled, card_write_flag = cards.CardWriteFlagOn,
                vat_rates = o.AllowedVatRates, max_backdate_days = WebInvoiceService.MaxBackdateDays,
                today = DateOnly.FromDateTime(DateTime.Now),
                modules = modules.Client(),   // modül durumları (menü / rota koruması; açılışta bir kez yüklenir)
                cert_days_left = days is < WebCertificate.WarnDaysBeforeExpiry ? days : null,   // yalnızca yenileme yaklaşınca
            });
        });

        // Şirket listesi (şirket seçici); şirketten bağımsız
        auth.MapGet("/companies", (CompanyRuntime rt) => Results.Json(CompanySetup.List(rt)));

        // Hızlı Satış (POS) kalıcı durumu (eklenen ürünler, ayarlar, bekleyen satışlar — şirket başına SQLite'ta)
        auth.MapGet("/pos/state", (Wolvox.Invoice.Core.Idempotency.SubmissionStore store) =>
        {
            static System.Text.Json.JsonElement? Parse(string? s)
            {
                if (string.IsNullOrWhiteSpace(s)) return null;
                try { return System.Text.Json.JsonDocument.Parse(s).RootElement.Clone(); } catch { return null; }
            }
            return Results.Json(new { pinned = Parse(store.GetPosJson("pinned")), settings = Parse(store.GetPosJson("settings")), held = Parse(store.GetPosJson("held")) });
        });
        auth.MapPost("/pos/state", (System.Text.Json.JsonElement body, HttpContext ctx, Wolvox.Invoice.Core.Idempotency.SubmissionStore store) =>
        {
            if (body.ValueKind != System.Text.Json.JsonValueKind.Object) return Results.BadRequest();
            var kv = new Dictionary<string, string>(StringComparer.Ordinal);
            if (body.TryGetProperty("pinned", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.Array) kv["pinned"] = p.GetRawText();
            if (body.TryGetProperty("settings", out var s) && s.ValueKind == System.Text.Json.JsonValueKind.Object) kv["settings"] = s.GetRawText();
            if (body.TryGetProperty("held", out var h) && h.ValueKind == System.Text.Json.JsonValueKind.Array) kv["held"] = h.GetRawText();
            store.SavePosJson(kv, ctx.User.Identity?.Name ?? "web");
            return Results.Json(new { ok = true });
        }).AddEndpointFilter(Csrf);

        auth.MapGet("/customers/list", async (string? q, int? page, int? size, string? number, string? missing, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.ListCustomersAsync(q, page, size, number, missing, ct)));
        auth.MapGet("/stocks/list", async (string? q, int? page, int? size, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.ListStocksAsync(q, page, size, ct)));
        auth.MapGet("/customers", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchCustomersAsync(q, ct)));

        auth.MapGet("/stocks", async (string? q, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SearchStocksAsync(q, ct)));

        // Stok ekle → "Etiketten oku": etiket fotoğrafından ürün adı / barkod önerisi (yapay zekâ; WOLVOX'a yazmaz, yalnızca formu doldurur)
        auth.MapPost("/cards/stocks/label", async (LabelRequest r, HttpContext ctx, AiLabelReader reader, WebUserStore users, CancellationToken ct) =>
            await AiLabelReader.HandleAsync(r, reader, users, ctx.User.Identity!.Name!, Ip(ctx), ct)).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        // Stok ekle → "Sanal pazar fiyatı": kullanıcının pazar yerinden kopyalayıp yapıştırdığı sayfa metninden fiyat okur (dışarıya istek yok; WOLVOX'a yazmaz)
        auth.MapPost("/cards/stocks/market-paste", (MarketPasteRequest r, HttpContext ctx, WebUserStore users) =>
            MarketPasteParser.Handle(r, users, ctx.User.Identity!.Name!, Ip(ctx))).AddEndpointFilter(Csrf);
        // Sanal pazar fiyatı → "Otomatik ara": pazar yerinin arama sayfasını (yalnızca kendi alan adı, https) okuyup JSON-LD fiyat verisini ayıklar; erişim engeli açık hata döner
        auth.MapPost("/cards/stocks/market-search", async (MarketSearchRequest r, HttpContext ctx, WebUserStore users, CancellationToken ct) =>
            await MarketSearch.HandleAsync(r, users, ctx.User.Identity!.Name!, Ip(ctx), ct)).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        auth.MapGet("/prices/lookup", async (string? code, PriceLookupService svc, CancellationToken ct) =>
            Results.Json(await svc.LookupAsync(code, ct)));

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

        // Uzaktan Destek: panelden gelen taslakların listesi, ayrıntı, onay, ret
        Partner.PartnerSetup.MapUzdStaff(auth, ctx => ctx.User.Identity!.Name!, ctx => ctx.User.Identity!.Name!, ctx => Ip(ctx),
            r => r.AddEndpointFilter(Csrf));
        // Satış kapısı: ürünlerden gelen satış kayıtları, onay, ret, cari, ürün eşlemesi
        Partner.SaleSetup.MapSaleStaff(auth, ctx => ctx.User.Identity!.Name!, ctx => ctx.User.Identity!.Name!, ctx => Ip(ctx),
            r => r.AddEndpointFilter(Csrf));

        auth.MapGet("/invoices/recent", async (WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.RecentAsync(WebInvoiceService.RecentCount, ct)));

        auth.MapGet("/invoices", async (string? from, string? to, string? include, WebInvoiceService svc, CancellationToken ct) =>
            await InvoiceList(from, to, include, svc, ct));

        // WOLVOX'ta kesilmiş gönderilmemiş faturayı EDM'ye taslak yükle (WOLVOX'a numara yazar; GİB'e gönderim yok)
        auth.MapPost("/invoices/{externalId}/edm-draft", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.SendWolvoxToEdmAsync(externalId, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        // Kolay Fatura'dan kesilip EDM adımı başarısız kalmış faturayı (e-Belge bekliyor) aynı UUID ile EDM'ye yeniden yükle
        auth.MapPost("/invoices/{externalId}/edm-retry", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.RetryEdmAsync(externalId, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        // Çöp kutusu: WOLVOX'ta silinmiş/iptal edilmiş faturanın Kolay Fatura kaydını listelerden kaldır (WOLVOX/EDM'ye dokunmaz)
        auth.MapPost("/invoices/{externalId}/delete", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.DeleteRecordAsync(externalId, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);

        auth.MapGet("/invoices/{externalId}/pdf", async (string externalId, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            PdfResponse(await svc.PdfAsync(externalId, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai");

        // Gelen faturalar: EDM gelen kutusu (yalnızca okuma; her istek EDM oturumu açar → kullanıcı başına sınır)
        auth.MapGet("/incoming", async (string? from, string? to, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            await IncomingList(from, to, ctx.User.Identity!.Name!, Ip(ctx), svc, ct)).RequireRateLimiting("ai");
        auth.MapGet("/incoming/{uuid}/pdf", async (string uuid, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            PdfResponse(await svc.IncomingPdfAsync(uuid, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai");
        // Toplu PDF: seçilen gelen faturaların PDF'leri (en çok 10; tarayıcı parçalara bölüp tek ZIP yapar; yalnızca okuma)
        auth.MapPost("/incoming/pdfs", async (WebInvoiceService.IncomingPdfBatchRequest req, HttpContext ctx, WebInvoiceService svc, CancellationToken ct) =>
            Results.Json(await svc.IncomingPdfBatchAsync(req, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("pdf-batch").AddEndpointFilter(Csrf);
        // Gelen e-fatura → alış faturası: önizleme (EDM'den UBL + WOLVOX salt okunur + DRY_RUN plan; yazım yok)
        auth.MapPost("/incoming/purchase-preview", async (IncomingPurchaseDraft d, HttpContext ctx, IncomingPurchaseService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(d, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        // "İşle": WOLVOX'a alış faturası (API'nin kaydet → onayla akışı; WriteGuard + WOLVOX_ALLOW_PURCHASE_WRITE)
        auth.MapPost("/incoming/purchase", async (IncomingPurchaseDraft d, HttpContext ctx, IncomingPurchaseService svc, CancellationToken ct) =>
            Results.Json(await svc.ProcessAsync(d, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        // Rapor: satış/alış faturaları (WOLVOX + Kolay Fatura) ve Zirve uyumlu Excel dökümü (salt okunur)
        auth.MapGet("/reports/invoices", async (string? from, string? to, string? kind, HttpContext ctx, InvoiceReportService svc, CancellationToken ct) =>
            await ReportList(from, to, kind, ctx.User.Identity!.Name!, Ip(ctx), svc, ct)).RequireRateLimiting("ai");
        auth.MapGet("/reports/invoices/zirve", async (string? from, string? to, string? kind, HttpContext ctx, InvoiceReportService svc, CancellationToken ct) =>
            await ReportZirve(from, to, kind, ctx.User.Identity!.Name!, Ip(ctx), svc, ct)).RequireRateLimiting("ai");

        // Periyodik faturalar: plan listesi + hatırlatma (entegrasyonun kendi deposu; WOLVOX'a yazmaz, fatura kesmez)
        auth.MapGet("/recurring", (RecurringService svc) => Results.Json(svc.List()));
        auth.MapGet("/recurring/summary", (RecurringService svc) => Results.Json(svc.Summary()));
        auth.MapPost("/recurring", async (RecurringInput i, HttpContext ctx, RecurringService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateAsync(i, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);
        // Güncelle/sil de POST: PHP geçidi ve cPanel yalnızca GET/POST geçirir
        auth.MapPost("/recurring/{id}", async (string id, RecurringInput i, HttpContext ctx, RecurringService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateAsync(id, i, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/recurring/{id}/delete", (string id, HttpContext ctx, RecurringService svc) =>
            Results.Json(svc.Delete(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapPost("/recurring/{id}/skip", (string id, HttpContext ctx, RecurringService svc) =>
            Results.Json(svc.Skip(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);

        // Stok sayımı: oturum + barkod okutma + adet + önizleme (WOLVOX salt okunur; stok güncelleme YOK)
        auth.MapGet("/stockcount/depots", async (StockCountService svc, CancellationToken ct) => Results.Json(await svc.DepotsAsync(ct)));
        auth.MapGet("/stockcount", (StockCountService svc) => Results.Json(svc.List()));
        auth.MapPost("/stockcount", async (StockCountCreateInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateAsync(i, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);
        auth.MapGet("/stockcount/{id}", (string id, StockCountService svc) => Results.Json(svc.Get(id)));
        // Sayım Excel'i: indir (salt okunur) / Excel'den içeri al (yalnızca açık sayıma; WOLVOX'a yazmaz)
        auth.MapGet("/stockcount/{id}/export", (string id, HttpContext ctx, StockCountService svc) => StockCountExcel(svc, id, ctx.User.Identity!.Name!, Ip(ctx))).RequireRateLimiting("ai");
        auth.MapPost("/stockcount/{id}/import", async (string id, StockCountImportInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.ImportAsync(id, i, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/stockcount/{id}/scan", async (string id, StockCountScanInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.ScanAsync(id, i, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/stockcount/{id}/items/{stockId:long}", (string id, long stockId, StockCountQuantityInput i, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.SetQuantity(id, stockId, i, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapPost("/stockcount/{id}/items/{stockId:long}/delete", (string id, long stockId, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.Remove(id, stockId, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        // "WOLVOX'a işle": WriteGuard + WOLVOX_ALLOW_STOCKCOUNT_WRITE (varsayılan kapalı); DRY_RUN'da yalnızca plan özeti; oturum başına bir kez
        auth.MapPost("/stockcount/{id}/commit", async (string id, StockCountCommitInput i, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.CommitAsync(id, i, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        // Tersine sayım: işlenmiş sayımın farklarını geri alacak yeni (açık) oturum hazırlar; yazım normal "WOLVOX'a işle" onayıyla
        auth.MapPost("/stockcount/{id}/reverse", async (string id, HttpContext ctx, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.ReverseAsync(id, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/stockcount/{id}/cancel", (string id, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.Cancel(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapGet("/stockcount/deleted", (StockCountService svc) => Results.Json(svc.ListDeleted()));
        auth.MapPost("/stockcount/{id}/delete", (string id, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.Delete(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapPost("/stockcount/{id}/restore", (string id, HttpContext ctx, StockCountService svc) =>
            Results.Json(svc.Restore(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapGet("/stockcount/find", async (string? q, StockLookupService svc, CancellationToken ct) => Results.Json(await svc.FindAsync(q, ct)));
        auth.MapGet("/stockcount/find/{id:long}", async (long id, StockLookupService svc, CancellationToken ct) => Results.Json(await svc.DetailAsync(id, ct)));
        auth.MapGet("/stockcount/{id}/preview", async (string id, StockCountService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(id, ct)));

        // Sipariş / teklif: kendi deposunda (WOLVOX'a yazmaz); faturaya aktarma mevcut fatura sihirbazı + onaylı akıştan (WebInvoiceDraft.SourceDocumentId)
        auth.MapGet("/documents", (string? type, string? status, string? q, DocumentService svc) => Results.Json(svc.List(type, status, q)));
        auth.MapGet("/documents/{id}", (string id, DocumentService svc) => Results.Json(svc.Get(id)));
        // Teklif / sipariş çıktısı: tek PDF (Yazdır önizlemesi ve PDF İndir aynı dosyayı kullanır); şirketin profili + logosu
        auth.MapGet("/documents/{id}/pdf", async (string id, HttpContext ctx, DocumentPdfService svc, CancellationToken ct) =>
            PdfResponse(await svc.BuildAsync(id, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai");
        // Satır fiyatı otomatik gelsin: stok kartının satış fiyatı 1 (salt okunur). "Fiyat Gör" (/prices) ucundan ayrı: o modül pasifken de çalışır; hangi modülün ucu olduğu `type` ile bellidir
        auth.MapGet("/documents/price", async (string? type, string? code, PriceLookupService svc, CancellationToken ct) =>
            DocumentService.IsKnownType(type) ? Results.Json(await svc.LookupAsync(code, ct)) : Results.Json(DocumentService.BadPriceType(), statusCode: 400));
        auth.MapPost("/documents", async (DocumentInputDto i, HttpContext ctx, DocumentService svc, CancellationToken ct) =>
            Results.Json(await svc.SaveAsync(i, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/documents/{id}/status", (string id, DocumentStatusDto i, HttpContext ctx, DocumentService svc) =>
            Results.Json(svc.SetStatus(id, i, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapPost("/documents/{id}/to-order", (string id, HttpContext ctx, DocumentService svc) =>
            Results.Json(svc.ToOrder(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);

        // Üretim modülü: talep, teknik inceleme, maliyet, teklif, iş emri, malzeme, kalite, sevkiyat, fatura/tahsilat bağlantısı, kapanış
        ShopFloorEndpoints.Map(auth, ctx => ctx.User.Identity!.Name!, Ip, rb => rb.AddEndpointFilter(Csrf));
        ProductionEndpoints.Map(auth, ctx => ctx.User.Identity!.Name!, Ip, rb => rb.AddEndpointFilter(Csrf));
        DespatchEndpoints.Map(auth, ctx => ctx.User.Identity!.Name!, Ip, rb => rb.AddEndpointFilter(Csrf));

        // Banka modülü (Faz 1): ekstre satırlarını içeri al, cariye eşle / atla / geri al (WOLVOX'a yazmaz; yalnızca cari varlığı salt okunur doğrulanır)
        auth.MapGet("/bank", (BankService svc) => Results.Json(svc.Info()));
        auth.MapPost("/bank/import", (BankImportDto i, HttpContext ctx, BankService svc) =>
            Results.Json(svc.Import(i, ctx.User.Identity!.Name!, Ip(ctx)))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/bank/{id}/assign", async (string id, BankAssignDto i, HttpContext ctx, BankService svc, CancellationToken ct) =>
            Results.Json(await svc.AssignAsync(id, i, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/bank/{id}/skip", (string id, BankNoteDto i, HttpContext ctx, BankService svc) =>
            Results.Json(svc.Skip(id, i, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapGet("/bank/accounts", async (BankService svc, CancellationToken ct) => Results.Json(await svc.AccountsAsync(ct)));
        auth.MapPost("/bank/accounts/map", async (BankAccountMapDto i, HttpContext ctx, BankService svc, CancellationToken ct) =>
            Results.Json(await svc.MapAccountAsync(i, ctx.User.Identity!.Name!, Ip(ctx), ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/bank/{id}/post", async (string id, BankPostDto i, HttpContext ctx, BankService svc, CancellationToken ct) =>
            Results.Json(await svc.PostAsync(id, i, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/bank/clear", (HttpContext ctx, BankService svc) => Results.Json(svc.ClearUnmatched(ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);
        auth.MapPost("/bank/{id}/reset", (string id, HttpContext ctx, BankService svc) =>
            Results.Json(svc.Reset(id, ctx.User.Identity!.Name!, Ip(ctx)))).AddEndpointFilter(Csrf);

        // Cari tahsilat / tediye: önizleme salt okunur; "işle" WOLVOX'a yazar (WriteGuard + WOLVOX_ALLOW_COLLECTION_WRITE, istemci kimliği başına bir kez)
        auth.MapGet("/collections", (CollectionService svc) => Results.Json(svc.Info()));
        auth.MapPost("/collections/preview", async (CollectionInputDto i, HttpContext ctx, CollectionService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(i, ctx.User.Identity!.Name!, ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/collections/{id}/delete", async (string id, HttpContext ctx, CollectionService svc, CancellationToken ct) =>
            Results.Json(await svc.DeleteAsync(id, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/collections", async (CollectionInputDto i, HttpContext ctx, CollectionService svc, CancellationToken ct) =>
            Results.Json(await svc.CommitAsync(i, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);

        // Cari ekle / Stok ekle: önizleme salt okunur, kayıt WOLVOX'a yazar (WriteGuard + WOLVOX_ALLOW_CARD_WRITE)
        auth.MapPost("/cards/customers/preview", async (CustomerCardRequest r, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewCustomerAsync(r, ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/cards/customers", async (CustomerCardRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateCustomerAsync(r, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapPost("/cards/stocks/preview", async (StockCardRequest r, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewStockAsync(r, ct))).AddEndpointFilter(Csrf);
        auth.MapPost("/cards/stocks", async (StockCardRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.CreateStockAsync(r, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        // Mevcut stok kartını düzenle (Stok sayımı → ürün adı): WriteGuard + WOLVOX_ALLOW_STOCK_UPDATE
        auth.MapGet("/cards/customers/{id:long}", async (long id, WebCardService svc, CancellationToken ct) => Results.Json(await svc.GetCustomerAsync(id, ct)));
        auth.MapPost("/cards/customers/{id:long}/update", async (long id, CustomerEditRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateCustomerAsync(id, r, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
        auth.MapGet("/cards/customers/{id:long}/status", async (long id, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.GetCustomerStatusAsync(id, ct)));
        auth.MapPost("/cards/customers/{id:long}/status", async (long id, CustomerStatusRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            r.Active is { } active ? Results.Json(await svc.SetCustomerActiveAsync(id, active, ctx.User.Identity!.Name!, Ip(ctx), ct))
                : Results.BadRequest(new { error_code = "VALIDATION_ERROR", errors = new[] { "active: zorunlu" } })).AddEndpointFilter(Csrf);
        auth.MapGet("/cards/stocks/{id:long}", async (long id, WebCardService svc, CancellationToken ct) => Results.Json(await svc.GetStockAsync(id, ct)));
        auth.MapPost("/cards/stocks/{id:long}/update", async (long id, StockCardRequest r, HttpContext ctx, WebCardService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateStockAsync(id, r, ctx.User.Identity!.Name!, Ip(ctx), ct))).RequireRateLimiting("ai").AddEndpointFilter(Csrf);
    }

    /// <summary>Faturalar sayfası (web ve PHP geçidi ortak): tarihler yyyy-MM-dd, boşsa son 30 gün.</summary>
    internal static async Task<IResult> InvoiceList(string? from, string? to, string? include, WebInvoiceService svc, CancellationToken ct)
    {
        static bool TryDate(string? s, out DateOnly? d)
        {
            d = null;
            if (string.IsNullOrWhiteSpace(s)) return true;
            if (!DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var v)) return false;
            d = v;
            return true;
        }
        if (!TryDate(from, out var f) || !TryDate(to, out var t))
            return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Tarih yyyy-MM-dd biçiminde olmalı." } }, statusCode: 400);
        // include=wolvox: WOLVOX'tan EDM'ye gönderilen faturalar da (Faturalar sayfasındaki düğme)
        return Results.Json(await svc.ListAsync(f, t, ct, includeWolvox: string.Equals(include, "wolvox", StringComparison.Ordinal)));
    }

    /// <summary>Gelen faturalar (web ve PHP geçidi ortak): tarihler yyyy-MM-dd, boşsa son 30 gün.</summary>
    internal static async Task<IResult> IncomingList(string? from, string? to, string user, string? ip, WebInvoiceService svc, CancellationToken ct)
    {
        static bool TryDate(string? s, out DateOnly? d)
        {
            d = null;
            if (string.IsNullOrWhiteSpace(s)) return true;
            if (!DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var v)) return false;
            d = v;
            return true;
        }
        if (!TryDate(from, out var f) || !TryDate(to, out var t))
            return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Tarih yyyy-MM-dd biçiminde olmalı." } }, statusCode: 400);
        return Results.Json(await svc.IncomingAsync(f, t, user, ip, ct));
    }

    private static bool TryReportArgs(string? from, string? to, string? kind, out DateOnly? f, out DateOnly? t, out string? k, out IResult? error)
    {
        static bool TryDate(string? s, out DateOnly? d)
        {
            d = null;
            if (string.IsNullOrWhiteSpace(s)) return true;
            if (!DateOnly.TryParseExact(s.Trim(), "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var v)) return false;
            d = v;
            return true;
        }
        k = kind is "giden" or "gelen" ? kind : null;
        error = null;
        if (!TryDate(from, out f) | !TryDate(to, out t))
        {
            error = Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Tarih yyyy-MM-dd biçiminde olmalı." } }, statusCode: 400);
            return false;
        }
        return true;
    }

    /// <summary>Rapor (web ve PHP geçidi ortak): tarihler yyyy-MM-dd (boşsa bu ay), kind giden / gelen / boş.</summary>
    internal static async Task<IResult> ReportList(string? from, string? to, string? kind, string user, string? ip, InvoiceReportService svc, CancellationToken ct) =>
        TryReportArgs(from, to, kind, out var f, out var t, out var k, out var error)
            ? Results.Json(await svc.ReportAsync(f, t, k, user, ip, ct)) : error!;

    /// <summary>Zirve Excel (.xlsx) ya da { error_code, errors }.</summary>
    internal static async Task<IResult> ReportZirve(string? from, string? to, string? kind, string user, string? ip, InvoiceReportService svc, CancellationToken ct)
    {
        if (!TryReportArgs(from, to, kind, out var f, out var t, out var k, out var error)) return error!;
        var r = await svc.ZirveAsync(f, t, k, user, ip, ct);
        return r.File is { } file
            ? Results.File(file, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", r.FileName)
            : Results.Json(new { error_code = r.ErrorCode, errors = new[] { r.Error } }, statusCode: r.Status);
    }

    /// <summary>Sayım Excel'i ya da { error_code, errors } (web ve PHP geçidi ortak).</summary>
    internal static IResult StockCountExcel(StockCountService svc, string id, string user, string? ip) =>
        svc.Export(id, user, ip) is { } r
            ? Results.File(r.File, "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", r.FileName)
            : Results.Json(new { error_code = "NOT_FOUND", errors = new[] { "Sayım oturumu bulunamadı." } }, statusCode: 404);

    /// <summary>PDF ya da { error_code, errors } (web ve PHP geçidi ortak).</summary>
    internal static IResult PdfResponse(WebInvoiceService.PdfResult r) =>
        r.Content is { } pdf
            ? Results.File(pdf, "application/pdf", r.FileName)
            : Results.Json(new { error_code = r.ErrorCode, errors = new[] { r.Error } }, statusCode: r.Status);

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

    internal static string? Ip(HttpContext ctx) => ctx.Connection.RemoteIpAddress?.ToString();
}
