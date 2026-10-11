using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;

namespace Wolvox.Invoice.Tests;

/// <summary>Çok şirketli çalışma (001 + 007): ayar katmanı, güvenli varsayılanlar, şirket seçimi ara katmanı.</summary>
public class CompanyTests
{
    private const string Root = @"C:\WolvoxInvoiceApi";

    private static Dictionary<string, string> Base(bool multi = true)
    {
        var env = new Dictionary<string, string>
        {
            ["API_KEY"] = "api-anahtari-api-anahtari-api-anahtari",
            ["WOLVOX_API_TARGET"] = "prod",
            ["WOLVOX_HOST"] = "localhost",
            ["WOLVOX_DATABASE"] = @"C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB",
            ["WOLVOX_USER"] = "SYSDBA",
            ["WOLVOX_PASSWORD"] = "gizli001",
            ["WOLVOX_WRITE_ALLOWED_DB"] = @"C:\AKINSOFT\Wolvox9\Database_FB\001\2022\WOLVOX.FDB",
            ["WOLVOX_COUNTER_ID"] = "22",
            ["WOLVOX_CASH_NAME"] = "PRODOS",
            ["WOLVOX_ALLOW_PRODUCTION_WRITE"] = "true",
            ["WOLVOX_ALLOW_CARD_WRITE"] = "true",
            ["WOLVOX_ALLOW_PURCHASE_WRITE"] = "true",
            ["WOLVOX_EBELGE"] = "true",
            ["ALLOW_DIRECT_DB_WRITE"] = "true",
            ["DRY_RUN"] = "false",
            ["EDM_API_URL"] = "https://akinsoftws.edmbilisim.com.tr/EFaturaEDM/EFaturaEDM.svc",
            ["EDM_API_ENV"] = "prod",
            ["EDM_API_USER"] = "kullanici001",
            ["EDM_API_PASSWORD"] = "sifre001",
            ["EDM_SEND_ENABLED"] = "true",
            ["AI_MODEL"] = "gpt-5.6-luna",
        };
        if (multi)
        {
            env["COMPANIES"] = "001,007";
            env["DEFAULT_COMPANY"] = "001";
            env["COMPANY_001_NAME"] = "Prodos Bilişim - Yaşar Yolasığmaz";
            env["COMPANY_007_NAME"] = "Yz Robotik - Emrullah Yolasığmaz";
        }
        return env;
    }

    private static Dictionary<string, string> With007(Dictionary<string, string> env)
    {
        env["COMPANY_007_WOLVOX_API_TARGET"] = "prod";
        env["COMPANY_007_WOLVOX_HOST"] = "localhost";
        env["COMPANY_007_WOLVOX_DATABASE"] = @"C:\AKINSOFT\Wolvox9\Database_FB\007\2022\WOLVOX.FDB";
        env["COMPANY_007_WOLVOX_USER"] = "SYSDBA";
        env["COMPANY_007_WOLVOX_PASSWORD"] = "gizli007";
        return env;
    }

    [Fact]
    public void TekSirket_EskiDavranisBirebir()
    {
        var env = Base(multi: false);
        var c = CompanyCatalog.FromEnv(env, Root);
        Assert.False(c.IsMulti);
        Assert.Equal("001", c.Default.Code);
        Assert.True(c.Default.IsDefault);
        Assert.Equal(Root, c.Default.ConfigRoot);
        foreach (var (k, v) in env) Assert.Equal(v, c.Default.Env[k]);   // hiçbir anahtar kaybolmaz
    }

    [Fact]
    public void Varsayilan_OnekliOlmayanAnahtarlariKullanir_AdVeKodEklenir()
    {
        var c = CompanyCatalog.FromEnv(With007(Base()), Root);
        Assert.True(c.IsMulti);
        Assert.Equal("001", c.Default.Code);
        Assert.Equal("Prodos Bilişim - Yaşar Yolasığmaz", c.Default.Name);
        Assert.Equal("gizli001", c.Default.Env["WOLVOX_PASSWORD"]);
        Assert.Equal("001", c.Default.Env["COMPANY_CODE"]);
        Assert.DoesNotContain(c.Default.Env.Keys, k => k.StartsWith("COMPANY_007_"));
        Assert.Equal(new[] { "001", "007" }, c.Companies.Select(x => x.Code));
    }

    [Fact]
    public void Ikinci_Sirket_001InDegerlerindenHicbiriniMirasAlmaz()
    {
        var c = CompanyCatalog.FromEnv(With007(Base()), Root);
        var s = c.Find("007")!;
        Assert.False(s.IsDefault);
        Assert.Equal(Path.Combine(Root, "companies", "007"), s.ConfigRoot);
        Assert.Equal(@"C:\AKINSOFT\Wolvox9\Database_FB\007\2022\WOLVOX.FDB", s.Env["WOLVOX_DATABASE"]);
        Assert.Equal("gizli007", s.Env["WOLVOX_PASSWORD"]);
        // 001'in şirkete özel / yazma / EDM anahtarları geçmez
        foreach (var k in new[] { "WOLVOX_WRITE_ALLOWED_DB", "WOLVOX_COUNTER_ID", "WOLVOX_CASH_NAME", "WOLVOX_ALLOW_PRODUCTION_WRITE",
                     "WOLVOX_ALLOW_CARD_WRITE", "WOLVOX_ALLOW_PURCHASE_WRITE", "WOLVOX_EBELGE", "ALLOW_DIRECT_DB_WRITE", "DRY_RUN",
                     "EDM_API_USER", "EDM_API_PASSWORD", "EDM_SEND_ENABLED" })
            Assert.False(s.Env.ContainsKey(k), k + " 001'den geçmemeli");
        // ortaklar geçer
        Assert.Equal("prod", s.Env["EDM_API_ENV"]);
        Assert.StartsWith("https://", s.Env["EDM_API_URL"]);
        Assert.Equal("gpt-5.6-luna", s.Env["AI_MODEL"]);
        Assert.Equal("007", s.Env["COMPANY_CODE"]);
        Assert.Equal("data/submissions-007.db", s.Env["SUBMISSION_DB_PATH"]);   // depo şirkete ayrı
    }

    [Fact]
    public void Ikinci_Sirket_VarsayilanOlarakSaltOkunur()
    {
        var s = CompanyCatalog.FromEnv(With007(Base()), Root).Find("007")!;
        var o = IntegrationOptions.FromEnv(s.Env);
        Assert.True(o.DryRun);                    // DRY_RUN 001'den geçmez; varsayılan true
        Assert.False(o.AllowDirectDbWrite);
        Assert.False(o.AllowPurchaseWrite);
        Assert.False(o.EBelge);
        Assert.False(WriteGuard.ProductionWriteEnabled(s.Env));
        var target = Wolvox.Invoice.Adapters.Wolvox.WolvoxConnectionOptions.FromEnv(s.Env, "prod");
        Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(o, s.Env, target, productionCapable: true));
    }

    [Fact]
    public void Ikinci_Sirket_YazmayiAcikcaAcabilir()
    {
        var env = With007(Base());
        env["COMPANY_007_ALLOW_DIRECT_DB_WRITE"] = "true";
        env["COMPANY_007_DRY_RUN"] = "false";
        env["COMPANY_007_WOLVOX_WRITE_ALLOWED_DB"] = env["COMPANY_007_WOLVOX_DATABASE"];
        env["COMPANY_007_WOLVOX_ALLOW_PRODUCTION_WRITE"] = "true";
        var s = CompanyCatalog.FromEnv(env, Root).Find("007")!;
        var o = IntegrationOptions.FromEnv(s.Env);
        var target = Wolvox.Invoice.Adapters.Wolvox.WolvoxConnectionOptions.FromEnv(s.Env, "prod");
        WriteGuard.Ensure(o, s.Env, target, productionCapable: true);
        // 001'in yazma kilidi 007'ye yetmez: 007 hedefi 001'in izinli DB'siyle uyuşmaz
        var env001 = CompanyCatalog.FromEnv(env, Root).Default.Env;
        Assert.Throws<InvalidOperationException>(() => WriteGuard.Ensure(IntegrationOptions.FromEnv(env001), env001, target, productionCapable: true));
    }

    [Theory]
    [InlineData("007", "007")]
    [InlineData(" 007 ", "007")]
    [InlineData("001", "001")]
    [InlineData("008", null)]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void Bul_BuyukKucukHarfDuyarsiz_BilinmeyenNull(string? code, string? expected) =>
        Assert.Equal(expected, CompanyCatalog.FromEnv(With007(Base()), Root).Find(code)?.Code);

    [Theory]
    [InlineData("001,../x")]
    [InlineData("001,toolongcode1")]
    [InlineData("001,a b")]
    public void GecersizKod_Reddedilir(string companies)
    {
        var env = Base();
        env["COMPANIES"] = companies;
        Assert.Throws<InvalidOperationException>(() => CompanyCatalog.FromEnv(env, Root));
    }

    [Fact]
    public void VarsayilanListedeYoksa_BasaEklenir_AdYoksaKod()
    {
        var env = Base(multi: false);
        env["COMPANIES"] = "007";
        env["DEFAULT_COMPANY"] = "001";
        var c = CompanyCatalog.FromEnv(env, Root);
        Assert.Equal(new[] { "001", "007" }, c.Companies.Select(x => x.Code));
        Assert.Equal("001", c.Default.Name);
    }

    // ---- Çalışma zamanı ----

    private static string TempDir()
    {
        var d = Path.Combine(Path.GetTempPath(), "kf-company-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(d);
        return d;
    }

    private static CompanyRuntime Runtime(Dictionary<string, string> env, string dir, out IServiceProvider root)
    {
        var catalog = CompanyCatalog.FromEnv(env, dir);
        var s = new ServiceCollection();
        s.AddLogging();
        s.AddSingleton(IntegrationOptions.FromEnv(catalog.Default.Env));
        root = s.BuildServiceProvider();
        return new CompanyRuntime(catalog, root, dir);
    }

    [Fact]
    public void Runtime_EksikAyar_YalnizcaOSirketiDusurur()
    {
        var dir = TempDir();
        try
        {
            using var rt = Runtime(Base(), dir, out _);   // 007 için hiç anahtar yok
            Assert.Null(rt.ProviderOf(rt.Catalog.Default));
            var ex = Assert.Throws<CompanyUnavailableException>(() => rt.ProviderOf(rt.Catalog.Find("007")!));
            Assert.Contains("007", ex.Message);
            Assert.DoesNotContain("gizli", ex.Message);   // gizli değer mesaja sızmaz
            var (o, problem) = rt.OptionsOf(rt.Catalog.Find("007")!);
            Assert.Null(o);
            Assert.NotNull(problem);
            Assert.NotNull(rt.OptionsOf(rt.Catalog.Default).Options);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Runtime_AyniVeritabani_Reddedilir()
    {
        var dir = TempDir();
        try
        {
            var env = With007(Base());
            env["COMPANY_007_WOLVOX_DATABASE"] = env["WOLVOX_DATABASE"];   // kopyala-yapıştır hatası
            using var rt = Runtime(env, dir, out _);
            var ex = Assert.Throws<CompanyUnavailableException>(() => rt.ProviderOf(rt.Catalog.Find("007")!));
            Assert.Contains("aynı", ex.Message);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Runtime_AyniIslemKaydi_Reddedilir()
    {
        var dir = TempDir();
        try
        {
            var env = With007(Base());
            env["COMPANY_007_SUBMISSION_DB_PATH"] = "data/submissions.db";   // 001'inkiyle aynı
            using var rt = Runtime(env, dir, out _);
            Assert.Throws<CompanyUnavailableException>(() => rt.ProviderOf(rt.Catalog.Find("007")!));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Runtime_DogruAyar_SirketeOzelServisler_AyriDepo()
    {
        var dir = TempDir();
        try
        {
            using var rt = Runtime(With007(Base()), dir, out _);
            var p = rt.ProviderOf(rt.Catalog.Find("007")!)!;
            var o = p.GetRequiredService<IntegrationOptions>();
            Assert.True(o.DryRun);
            Assert.False(o.AllowDirectDbWrite);
            Assert.Equal("007", p.GetRequiredService<CompanyInfo>().Code);
            Assert.Equal("gizli007", p.GetRequiredService<IReadOnlyDictionary<string, string>>()["WOLVOX_PASSWORD"]);
            Assert.True(File.Exists(Path.Combine(dir, "data", "submissions-007.db")));
            Assert.NotNull(p.GetRequiredService<InvoiceApiService>());
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { /* SQLite dosyası bırakılmamış olabilir */ } }
    }

    [Fact]
    public void Liste_SaltOkunurIsaretlenir_BozukSirketKullanilamaz()
    {
        var dir = TempDir();
        try
        {
            using var rt = Runtime(Base(), dir, out _);   // 007 yapılandırılmamış
            var list = CompanySetup.List(rt);
            var json = System.Text.Json.JsonSerializer.Serialize(list);
            Assert.Contains("\"multi\":true", json);
            Assert.Contains("\"code\":\"007\"", json);
            Assert.Contains("\"available\":false", json);
            Assert.DoesNotContain("gizli", json);
        }
        finally { Directory.Delete(dir, true); }
    }

    // ---- Ara katman (gerçek Kestrel) ----

    [Fact]
    public async Task AraKatman_SirketBasligi_DogruSaglayici_BilinmeyeneRed_CanliSunucu()
    {
        var dir = TempDir();
        try
        {
            var catalog = CompanyCatalog.FromEnv(With007(Base()), dir);
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton(catalog);
            builder.Services.AddSingleton(IntegrationOptions.FromEnv(catalog.Default.Env));
            builder.Services.AddSingleton(new CompanyInfo("001", catalog.Default.Name, true));
            builder.Services.AddSingleton(sp => new CompanyRuntime(catalog, sp, dir));
            await using var app = builder.Build();
            app.UseCompany();
            app.MapGet("/gateway/v1/whoami", (CompanyInfo c, IntegrationOptions o) => $"{c.Code}|{o.DryRun}|{o.AllowDirectDbWrite}|{CompanyAmbient.Current}");
            app.MapGet("/gateway/v1/companies", (CompanyRuntime rt) => Results.Json(CompanySetup.List(rt)));
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            async Task<(HttpStatusCode, string)> Get(string path, string? company)
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, path);
                if (company is not null) req.Headers.Add(CompanyRuntime.Header, company);
                var r = await http.SendAsync(req);
                return (r.StatusCode, await r.Content.ReadAsStringAsync());
            }

            Assert.Equal((HttpStatusCode.OK, "001|False|True|001"), await Get("/gateway/v1/whoami", null));      // başlık yok → varsayılan
            Assert.Equal((HttpStatusCode.OK, "001|False|True|001"), await Get("/gateway/v1/whoami", "001"));
            Assert.Equal((HttpStatusCode.OK, "007|True|False|007"), await Get("/gateway/v1/whoami", "007"));     // 007 salt okunur, kendi ayarları
            Assert.Equal((HttpStatusCode.OK, "007|True|False|007"), await Get("/gateway/v1/whoami", " 007 "));
            Assert.Equal(HttpStatusCode.BadRequest, (await Get("/gateway/v1/whoami", "999")).Item1);
            Assert.Contains("UNKNOWN_COMPANY", (await Get("/gateway/v1/whoami", "../x")).Item2);
            // şirket listesi şirketten bağımsız: bilinmeyen başlık bile liste isteğini düşürmez
            Assert.Equal(HttpStatusCode.OK, (await Get("/gateway/v1/companies", "999")).Item1);
            await app.StopAsync();
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { /* yoksay */ } }
    }

    [Fact]
    public async Task AraKatman_BozukSirket503_VarsayilanEtkilenmez_CanliSunucu()
    {
        var dir = TempDir();
        try
        {
            var catalog = CompanyCatalog.FromEnv(Base(), dir);   // 007 yapılandırılmamış
            var builder = WebApplication.CreateSlimBuilder();
            builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
            builder.Services.AddSingleton(catalog);
            builder.Services.AddSingleton(new CompanyInfo("001", catalog.Default.Name, true));
            builder.Services.AddSingleton(sp => new CompanyRuntime(catalog, sp, dir));
            await using var app = builder.Build();
            app.UseCompany();
            app.MapGet("/api/v1/whoami", (CompanyInfo c) => c.Code);
            await app.StartAsync();
            using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

            using var bad = new HttpRequestMessage(HttpMethod.Get, "/api/v1/whoami");
            bad.Headers.Add(CompanyRuntime.Header, "007");
            var r = await http.SendAsync(bad);
            Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
            Assert.Contains("COMPANY_UNAVAILABLE", await r.Content.ReadAsStringAsync());
            Assert.Equal("001", await http.GetStringAsync("/api/v1/whoami"));
            await app.StopAsync();
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { /* yoksay */ } }
    }

    [Fact]
    public void IslemKaydi_SirketKoduYazilir()
    {
        using var store = new WebUserStore("Data Source=:memory:");
        store.Audit("u", "invoice", "OK", "WEB-a");
        using (CompanyAmbient.Use("007")) store.Audit("u", "invoice", "OK", "WEB-b");
        Assert.Null(CompanyAmbient.Current);
        Assert.Equal(2, store.Recent("invoice", 10).Count);
    }
}
