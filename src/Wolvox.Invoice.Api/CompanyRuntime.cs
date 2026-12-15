using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api;

/// <summary>Bir şirketin yapılandırması geçersiz ya da eksik (mesaj gizli değer içermez).</summary>
public sealed class CompanyUnavailableException(string message) : Exception(message);

/// <summary>
/// Şirket başına çalışma nesneleri: WOLVOX bağlantısı, işlem kaydı (SQLite), varsayılan değer profili, EDM/yazma ayarları.
/// Varsayılan şirket doğrudan ana DI'dır (hiçbir şey değişmez: tek şirket davranışı birebir). Diğer şirketler için ayrı bir
/// servis sağlayıcısı kurulur (tembel: ilk istekte). Bir şirketin yapılandırma hatası yalnızca o şirketin isteklerini düşürür,
/// varsayılan şirketi ve servisin açılışını etkilemez.
/// </summary>
public sealed class CompanyRuntime : IDisposable
{
    public const string Header = "X-Company";

    private readonly IServiceProvider _root;
    private readonly string _rootDir;
    private readonly Dictionary<string, Lazy<Built>> _built = new(StringComparer.OrdinalIgnoreCase);

    public CompanyCatalog Catalog { get; }

    public CompanyRuntime(CompanyCatalog catalog, IServiceProvider root, string rootDir)
    {
        Catalog = catalog;
        _root = root;
        _rootDir = rootDir;
        foreach (var c in catalog.Companies.Where(c => !c.IsDefault))
        {
            var def = c;
            _built[c.Code] = new Lazy<Built>(() => Build(def), LazyThreadSafetyMode.ExecutionAndPublication);
        }
    }

    private sealed record Built(ServiceProvider Provider, IntegrationOptions Options, WolvoxConnectionOptions Connection);

    /// <summary>Şirketin servis sağlayıcısı. Varsayılan şirket için null (ana DI kullanılır). Yapılandırma hatasında <see cref="CompanyUnavailableException"/>.</summary>
    public IServiceProvider? ProviderOf(CompanyDefinition company)
    {
        if (company.IsDefault) return null;
        try { return _built[company.Code].Value.Provider; }
        catch (CompanyUnavailableException) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or IOException or UnauthorizedAccessException)
        {
            throw new CompanyUnavailableException($"{company.Code} şirketi yapılandırılmamış ya da hatalı: {ex.Message.Split('\n')[0]}");
        }
    }

    /// <summary>Şirketin çalışma ayarları (yazma açık mı, hedef, EDM, kart). Hata ise null ve <paramref name="problem"/> dolar.</summary>
    public (IntegrationOptions? Options, string? Problem) OptionsOf(CompanyDefinition company)
    {
        if (company.IsDefault) return (_root.GetRequiredService<IntegrationOptions>(), null);
        try { ProviderOf(company); return (_built[company.Code].Value.Options, null); }
        catch (CompanyUnavailableException ex) { return (null, ex.Message); }
    }

    private Built Build(CompanyDefinition company)
    {
        var env = company.Env;
        var options = IntegrationOptions.FromEnv(env);
        var target = env.GetValueOrDefault("WOLVOX_API_TARGET", "test");
        WolvoxConnectionOptions conn;
        try { conn = WolvoxConnectionOptions.FromEnv(env, target); }
        catch (InvalidOperationException ex)
        {
            var keys = target == "test" ? "COMPANY_{0}_WOLVOX_TEST_HOST / _TEST_DB / _TEST_USER / _TEST_PASSWORD" : "COMPANY_{0}_WOLVOX_HOST / _DATABASE / _USER / _PASSWORD";
            throw new CompanyUnavailableException($"{ex.Message.Replace(".env içinde WOLVOX", "WOLVOX").Replace(" boş", " tanımlı değil")} (şirket {company.Code}; gerekli: {string.Format(keys, company.Code)} ve COMPANY_{company.Code}_WOLVOX_API_TARGET)");
        }

        // İki şirket aynı veritabanına bakamaz (kopyala-yapıştır hatası: faturalar yanlış şirkete düşerdi)
        var defaultEnv = Catalog.Default.Env;
        var defaultTarget = defaultEnv.GetValueOrDefault("WOLVOX_API_TARGET", "test");
        try
        {
            var def = WolvoxConnectionOptions.FromEnv(defaultEnv, defaultTarget);
            if (string.Equals(def.Database.Trim(), conn.Database.Trim(), StringComparison.OrdinalIgnoreCase)
                && string.Equals(def.Host.Trim(), conn.Host.Trim(), StringComparison.OrdinalIgnoreCase) && def.Port == conn.Port)
                throw new CompanyUnavailableException($"{company.Code} şirketinin veritabanı varsayılan şirketle aynı; farklı bir WOLVOX veritabanı verin.");
        }
        catch (InvalidOperationException) { /* varsayılan şirketin kendi hatası burada ilgisiz */ }

        var storePath = Path.IsPathRooted(options.SubmissionDbPath) ? options.SubmissionDbPath : Path.Combine(_rootDir, options.SubmissionDbPath);
        var defaultStore = Path.GetFullPath(Path.IsPathRooted(Catalog.Default.Env.GetValueOrDefault("SUBMISSION_DB_PATH", "data/submissions.db"))
            ? Catalog.Default.Env["SUBMISSION_DB_PATH"]
            : Path.Combine(_rootDir, Catalog.Default.Env.GetValueOrDefault("SUBMISSION_DB_PATH", "data/submissions.db")));
        if (string.Equals(Path.GetFullPath(storePath), defaultStore, StringComparison.OrdinalIgnoreCase))
            throw new CompanyUnavailableException($"{company.Code} şirketinin işlem kaydı dosyası varsayılan şirketle aynı; COMPANY_{company.Code}_SUBMISSION_DB_PATH ayrı olmalı.");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(storePath))!);

        // Varsayılan değer profili: şirkete özel dosya varsa o, yoksa ortak (aynı WOLVOX sürümü şeması)
        var ownProfile = Path.Combine(company.ConfigRoot, "config", "wolvox-default-zeros.json");
        var sharedProfile = Path.Combine(_rootDir, "config", "wolvox-default-zeros.json");
        var profilePath = File.Exists(ownProfile) ? ownProfile : sharedProfile;
        var profile = File.Exists(profilePath) ? DefaultValueProfile.Load(profilePath) : null;

        var db = new WolvoxReadOnlyDb(conn);
        var store = SubmissionStore.OpenFile(storePath);
        var paths = new ApiPaths(company.ConfigRoot);

        var s = new ServiceCollection();
        s.AddSingleton(options);
        s.AddSingleton<IReadOnlyDictionary<string, string>>(env);
        s.AddSingleton(db);
        s.AddSingleton(store);
        s.AddSingleton(_ => profile!);
        s.AddSingleton(paths);
        s.AddSingleton(new CompanyInfo(company.Code, company.Name, false));
        s.AddSingleton<InvoiceApiService>();
        s.AddSingleton(sp => new WolvoxDirectory(sp.GetRequiredService<WolvoxReadOnlyDb>()));
        s.AddSingleton(sp => new CardWriteService(sp.GetRequiredService<WolvoxReadOnlyDb>()));
        s.AddSingleton<WebCardService>();
        s.AddScoped<WebInvoiceService>();
        s.AddScoped<IncomingPurchaseService>();
        s.AddScoped<RecurringService>();
        s.AddScoped<StockCountService>();
        s.AddScoped<CollectionService>();
        s.AddScoped<BankService>();
        s.AddScoped<DocumentService>();
        s.AddScoped<DespatchService>();  // e-İrsaliye (WOLVOX'a yazmaz) — hem WebSetup hem CompanyRuntime'a kayıtlı olmalı
        s.AddSingleton<IDespatchCatalog, WolvoxDespatchCatalog>();
        s.AddScoped<ShopFloorService>();
        s.AddScoped<ProductionService>();
        s.AddScoped<ModuleService>();
        s.AddScoped<CompanyProfileService>();
        s.AddSingleton<ICustomerContactReader, WolvoxCustomerContactReader>();
        s.AddScoped<DocumentPdfService>();
        s.AddScoped<StockLookupService>();
        s.AddScoped<PriceLookupService>();
        s.AddScoped<AccountantService>();
        s.AddScoped<InvoiceReportService>();
        // Uzaktan Destek paneli (şirket başına tek örnek: kilit ortak) — hem Program.cs hem CompanyRuntime'a kayıtlı olmalı
        s.AddSingleton<Partner.IUzdBackend, Partner.UzdBackend>();
        var partner = Partner.PartnerOptions.FromEnv(Catalog.Default.Env);   // panel kapısı tek: ana ayardan
        s.AddSingleton(sp => new Partner.UzdService(sp.GetRequiredService<SubmissionStore>(), sp.GetRequiredService<Partner.IUzdBackend>(),
            Partner.UzdSettings.FromEnv(env), options, sp.GetRequiredService<ILogger<Partner.UzdService>>())
        {
            PanelConnected = partner.Allows(company.Code, Catalog.Default.Code),
            CompanyCode = company.Code,
        });
        // Satış kapısı (şirket başına tek örnek) — hem Program.cs hem CompanyRuntime'a kayıtlı olmalı
        s.AddSingleton(sp => new Partner.SaleService(sp.GetRequiredService<SubmissionStore>(), sp.GetRequiredService<Partner.IUzdBackend>(),
            options, sp.GetRequiredService<ILogger<Partner.SaleService>>())
        {
            Enabled = partner.AllowsSales(company.Code),
            CompanyCode = company.Code,
            Admins = Partner.SaleSetup.Admins(Catalog.Default.Env),
        });
        // Ortak (şirketten bağımsız) servisler ana DI'dan
        s.AddSingleton(_ => _root.GetRequiredService<ILoggerFactory>());
        s.AddSingleton(typeof(ILogger<>), typeof(Logger<>));
        s.AddSingleton(_ => _root.GetRequiredService<WebUserStore>());
        s.AddSingleton(_ => _root.GetRequiredService<AiOptions>());
        s.AddTransient(_ => _root.GetRequiredService<AiInvoiceParser>());
        s.AddTransient(_ => _root.GetRequiredService<AiLabelReader>());
        s.AddSingleton(_ => _root.GetRequiredService<TcmbRates>());
        s.AddSingleton(_ => _root.GetRequiredService<IsbankRates>());
        s.AddSingleton(_ => _root.GetRequiredService<WebOptions>());
        s.AddSingleton(_ => _root.GetRequiredService<GatewayOptions>());
        return new Built(s.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = false }), options, conn);
    }

    public void Dispose()
    {
        foreach (var l in _built.Values)
            if (l.IsValueCreated && l.Value is { } b)
            {
                b.Provider.GetService<SubmissionStore>()?.Dispose();
                b.Provider.Dispose();
            }
    }
}

/// <summary>İstekteki şirket (UI gösterimi ve yanıtlar için).</summary>
public sealed record CompanyInfo(string Code, string Name, bool IsDefault);

public static class CompanySetup
{
    /// <summary>
    /// Şirket seçimi ara katmanı: <c>X-Company</c> başlığı (boşsa varsayılan şirket). Varsayılan dışı şirkette istek, o şirketin
    /// servis sağlayıcısıyla çalışır. Bilinmeyen kod → 400, yapılandırması bozuk şirket → 503. İşlem kaydına şirket kodu yazılır.
    /// Şirket listesi uçları (<c>/companies</c>) şirketten bağımsızdır.
    /// </summary>
    /// <remarks>Panel kapısı (/partner) buradan geçmez: şirketi gövdeye göre <see cref="Partner.UzdHub"/> seçer; X-Company yok sayılır.</remarks>
    public static void UseCompany(this WebApplication app)
    {
        var rt = app.Services.GetRequiredService<CompanyRuntime>();
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            var apiPath = path.StartsWithSegments("/api") || path.StartsWithSegments("/web/api") || path.StartsWithSegments("/gateway");
            if (!apiPath || path.Value!.EndsWith("/companies", StringComparison.Ordinal)) { await next(); return; }

            var asked = ctx.Request.Headers[CompanyRuntime.Header].ToString().Trim();
            var company = asked.Length == 0 ? rt.Catalog.Default : rt.Catalog.Find(asked);
            if (company is null)
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsJsonAsync(new { error_code = "UNKNOWN_COMPANY", errors = new[] { "Bilinmeyen şirket." } });
                return;
            }
            ctx.Items["company"] = company;
            using var _ = CompanyAmbient.Use(rt.Catalog.IsMulti ? company.Code : null);
            IServiceProvider? provider;
            try { provider = rt.ProviderOf(company); }
            catch (CompanyUnavailableException ex)
            {
                app.Logger.LogError("Şirket {Company} kullanılamıyor: {Reason}", company.Code, ex.Message);
                ctx.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                await ctx.Response.WriteAsJsonAsync(new { error_code = "COMPANY_UNAVAILABLE", errors = new[] { ex.Message } });
                return;
            }
            if (provider is null) { await next(); return; }   // varsayılan şirket: ana DI

            // Şirket servisleri öncelikli; geri kalan her şey (CSRF, TLS, kullanıcı deposu ...) isteğin kendi kapsamından
            await using var scope = provider.CreateAsyncScope();
            var original = ctx.RequestServices;
            ctx.RequestServices = new FallbackServiceProvider(scope.ServiceProvider, original);
            try { await next(); }
            finally { ctx.RequestServices = original; }
        });
    }

    private sealed class FallbackServiceProvider(IServiceProvider primary, IServiceProvider fallback) : IServiceProvider
    {
        public object? GetService(Type serviceType) => primary.GetService(serviceType) ?? fallback.GetService(serviceType);
    }

    /// <summary>Panel kapısının şirket koordinatörü: katalogdaki her şirket, izin ve şirket servisi.</summary>
    public static Partner.UzdHub PartnerHub(IServiceProvider root, Partner.PartnerOptions partner)
    {
        var rt = root.GetRequiredService<CompanyRuntime>();
        var log = root.GetRequiredService<ILoggerFactory>().CreateLogger("Partner");
        var main = partner.DefaultCompany(rt.Catalog.Default.Code);
        var companies = rt.Catalog.Companies.Select(c => new Partner.UzdCompany(c.Code, c.Name, partner.Allows(c.Code, rt.Catalog.Default.Code),
            string.Equals(c.Code, main, StringComparison.OrdinalIgnoreCase), rt.Catalog.IsMulti ? c.Code : null, () =>
            {
                try { return (rt.ProviderOf(c) ?? root).GetRequiredService<Partner.UzdService>(); }
                catch (CompanyUnavailableException ex)
                {
                    log.LogError("Panel kapısı: şirket {Company} kullanılamıyor: {Reason}", c.Code, ex.Message);
                    return null;
                }
            })).ToList();
        foreach (var code in partner.Companies.Where(code => rt.Catalog.Find(code) is null))
            log.LogWarning("PARTNER_COMPANIES: bilinmeyen şirket kodu yok sayıldı: {Code}", code);
        return new Partner.UzdHub(companies, partner.Companies.Count > 0, log);
    }

    /// <summary>Satış kapısının şirket koordinatörü: katalogdaki her şirket, izin (PARTNER_SALES_COMPANIES) ve şirket servisi.</summary>
    public static Partner.SaleHub SalesHub(IServiceProvider root, Partner.PartnerOptions partner)
    {
        var rt = root.GetRequiredService<CompanyRuntime>();
        var log = root.GetRequiredService<ILoggerFactory>().CreateLogger("Partner");
        var companies = rt.Catalog.Companies.Select(c => new Partner.SaleCompany(c.Code, partner.AllowsSales(c.Code),
            rt.Catalog.IsMulti ? c.Code : null, () =>
            {
                try { return (rt.ProviderOf(c) ?? root).GetRequiredService<Partner.SaleService>(); }
                catch (CompanyUnavailableException ex)
                {
                    log.LogError("Satış kapısı: şirket {Company} kullanılamıyor: {Reason}", c.Code, ex.Message);
                    return null;
                }
            })).ToList();
        return new Partner.SaleHub(companies, log);
    }

    /// <summary>Panel kapısının cari eşitleme servisi: şirket başına WOLVOX salt okunur bağlantısı.</summary>
    public static Partner.CariSnapshotService PartnerCari(IServiceProvider root, Partner.PartnerOptions partner)
    {
        var (companies, log) = CariCompaniesOf(root, "PARTNER_CARI_COMPANIES", partner.CariCompanies, partner.AllowsCari);
        return new Partner.CariSnapshotService(companies, partner.CariCompanies.Count > 0, log);
    }

    /// <summary>Panel kapısının numarayla cari sorgu servisi (aynı salt okunur kaynak).</summary>
    public static Partner.CariLookupService PartnerCariLookup(IServiceProvider root, Partner.PartnerOptions partner)
    {
        var (companies, log) = CariCompaniesOf(root, "PARTNER_CARI_LOOKUP_COMPANIES", partner.CariLookupCompanies, partner.AllowsCariLookup);
        return new Partner.CariLookupService(companies, partner.CariLookupCompanies.Count > 0, partner.CariLookupDailyLimit, log);
    }

    private static (List<Partner.CariCompany> Companies, ILogger Log) CariCompaniesOf(IServiceProvider root, string key,
        IReadOnlyList<string> listed, Func<string, string, bool> allows)
    {
        var rt = root.GetRequiredService<CompanyRuntime>();
        var log = root.GetRequiredService<ILoggerFactory>().CreateLogger("Partner");
        var companies = rt.Catalog.Companies.Select(c => new Partner.CariCompany(c.Code, allows(c.Code, rt.Catalog.Default.Code),
            rt.Catalog.IsMulti ? c.Code : null, () =>
            {
                try
                {
                    var db = (rt.ProviderOf(c) ?? root).GetRequiredService<WolvoxReadOnlyDb>();
                    return new Partner.CariSource(Core.Partner.CariContract.SourceId(db.Options.Host, db.Options.Port, db.Options.Database),
                        new CustomerSnapshotReader(db).ReadAllAsync);
                }
                catch (CompanyUnavailableException ex)
                {
                    log.LogError("Panel cari ucu: şirket {Company} kullanılamıyor: {Reason}", c.Code, ex.Message);
                    return null;
                }
            })).ToList();
        // Yanlış ayar fatura işini durdurmasın: yalnız o şirketin cari ucu kapalı kalır
        foreach (var code in listed.Where(code => rt.Catalog.Find(code) is null || !allows(code, rt.Catalog.Default.Code)))
            log.LogWarning("{Key}: {Code} panel şirketleri arasında değil (PARTNER_COMPANIES); bu şirket için uç kapalı.", key, code);
        return (companies, log);
    }

    /// <summary>Şirket listesi (şirket seçici): kod, ad, varsayılan mı, yazma açık mı, kullanılabilir mi.</summary>
    public static object List(CompanyRuntime rt) => new
    {
        multi = rt.Catalog.IsMulti,
        default_company = rt.Catalog.Default.Code,
        companies = rt.Catalog.Companies.Select(c =>
        {
            var (o, problem) = rt.OptionsOf(c);
            return new
            {
                code = c.Code, name = c.Name, is_default = c.IsDefault,
                available = o is not null,
                read_only = o is null || !(o.AllowDirectDbWrite && !o.DryRun),
                problem,
            };
        }).ToList(),
    };
}
