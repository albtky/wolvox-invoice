using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Wolvox.Invoice.Api.Web;

namespace Wolvox.Invoice.Tests;

/// <summary>PHP geçidi: ayrı port, ayrı anahtar, dışarıya HTTPS + IP listesi.</summary>
public class GatewayTests
{
    private const string ApiKey = "api-anahtari-api-anahtari-api-anahtari";
    private const string GwKey = "gecit-anahtari-gecit-anahtari-gecit-1234";
    private static readonly string[] Api = { "http://localhost:5080" };
    private static readonly WebOptions WebOff = new(false, new[] { "https://0.0.0.0:8443" }, null, null, false, true, 30, "web.db", "x");

    private static GatewayOptions Gw(string url, string? key = GwKey, string? ips = null) =>
        new(true, new[] { url }, key, GatewayOptions.ParseNetworks(ips));

    [Theory]
    [InlineData("http://localhost:9090", GwKey, null, true)]                 // tünel / yerel deneme
    [InlineData("http://0.0.0.0:9090", GwKey, "203.0.113.7", false)]       // dışarıya düz HTTP
    [InlineData("https://0.0.0.0:9443", GwKey, null, false)]               // dışarıya açık, IP listesi yok (ve sertifika yok)
    [InlineData("http://localhost:5080", GwKey, null, false)]              // API portuyla aynı
    [InlineData("http://localhost:9090", "kisa", null, false)]             // anahtar kısa
    [InlineData("http://localhost:9090", ApiKey, null, false)]             // API_KEY ile aynı
    public void Ayarlar_GuvensizseBaslamaz(string url, string key, string? ips, bool ok)
    {
        var g = Gw(url, key, ips);
        if (ok) g.Validate(Api, WebOff, ApiKey);
        else Assert.Throws<InvalidOperationException>(() => g.Validate(Api, WebOff, ApiKey));
    }

    [Fact]
    public void Ayarlar_WebPortuylaCakismaz_KapaliysaDenetlenmez()
    {
        var web = new WebOptions(true, new[] { "http://localhost:8090" }, null, null, false, true, 30, "web.db", "x");
        Assert.Throws<InvalidOperationException>(() => Gw("http://localhost:8090").Validate(Api, web, ApiKey));
        Gw("http://localhost:9090").Validate(Api, web, ApiKey);
        new GatewayOptions(false, new[] { "http://0.0.0.0:1" }, null, Array.Empty<IPNetwork>()).Validate(Api, web, ApiKey);
    }

    [Fact]
    public void IpListesi_TekIpVeCidr()
    {
        var g = Gw("https://0.0.0.0:9443", ips: "203.0.113.7, 198.51.100.0/24, 2001:db8::/32");
        Assert.True(g.IsAllowed(IPAddress.Parse("203.0.113.7")));
        Assert.False(g.IsAllowed(IPAddress.Parse("203.0.113.8")));
        Assert.True(g.IsAllowed(IPAddress.Parse("198.51.100.250")));
        Assert.True(g.IsAllowed(IPAddress.Parse("::ffff:198.51.100.9")));     // IPv4-eşlenmiş IPv6 (Kestrel çift yığın)
        Assert.True(g.IsAllowed(IPAddress.Parse("2001:db8::1")));
        Assert.True(g.IsAllowed(IPAddress.Loopback));                          // aynı makine / tünel
        Assert.False(g.IsAllowed(IPAddress.Parse("192.0.2.1")));
        Assert.False(g.IsAllowed(null));
        Assert.Throws<InvalidOperationException>(() => GatewayOptions.ParseNetworks("203.0.113.7/24"));   // ağ adresi değil
        Assert.Throws<InvalidOperationException>(() => GatewayOptions.ParseNetworks("sunucu.ornek"));
    }

    [Theory]
    [InlineData(5080, "/api/v1/invoices", true)]
    [InlineData(5080, "/gateway/v1/config", false)]   // geçit API portunda yok
    [InlineData(5080, "/", false)]
    [InlineData(8090, "/", true)]
    [InlineData(8090, "/web/api/me", true)]
    [InlineData(8090, "/api/v1/invoices", false)]      // API web portunda yok
    [InlineData(8090, "/gateway/v1/config", false)]
    [InlineData(9443, "/gateway/v1/config", true)]
    [InlineData(9443, "/api/v1/invoices", false)]      // API geçit portunda yok
    [InlineData(9443, "/web/api/me", false)]
    [InlineData(9443, "/index.html", false)]
    public void PortAyrimi(int port, string path, bool allowed) =>
        Assert.Equal(allowed, WebSetup.PathAllowedOnPort(port, new PathString(path), new HashSet<int> { 8090 }, new HashSet<int> { 9443 }));

    [Theory]
    [InlineData("true", "true", true)]
    [InlineData("true", "false", false)]    // EDM gönderimi kapalı: anahtar devre dışı
    [InlineData("false", "true", false)]    // e-belge kapalı
    [InlineData("true", null, false)]
    public void EdmTaslakAnahtari_SunucuAyarina_Bagli(string eBelge, string? edmSend, bool expected)
    {
        var env = new Dictionary<string, string> { ["WOLVOX_EBELGE"] = eBelge };
        if (edmSend is not null) env["EDM_SEND_ENABLED"] = edmSend;
        Assert.Equal(expected, WebSetup.EdmUploadEnabled(Wolvox.Invoice.Core.Config.IntegrationOptions.FromEnv(env), env));
    }

    [Fact]
    public void Taslak_EdmyeGonder_VarsayilanAcik()
    {
        var o = new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web)
            { PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.SnakeCaseLower };
        Assert.True(System.Text.Json.JsonSerializer.Deserialize<WebInvoiceDraft>("{\"customer_code\":\"C1\"}", o)!.SendToEdm);
        Assert.False(System.Text.Json.JsonSerializer.Deserialize<WebInvoiceDraft>("{\"send_to_edm\":false}", o)!.SendToEdm);
    }

    [Fact]
    public async Task Anahtar_SabitZamanliKarsilastirma_CanliSunucu()
    {
        var gw = Gw("http://localhost:9090");
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.ConfigureKestrel(k => k.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.Use(async (ctx, next) => { if (await GatewaySetup.AuthorizeAsync(ctx, gw)) await next(); });
        app.MapGet("/gateway/v1/config", () => "ok");
        await app.StartAsync();
        using var http = new HttpClient { BaseAddress = new Uri(app.Urls.First()) };

        async Task<HttpStatusCode> Get(string? key)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, "/gateway/v1/config");
            if (key is not null) req.Headers.Add(GatewaySetup.KeyHeader, key);
            return (await http.SendAsync(req)).StatusCode;
        }
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(null));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(""));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(GwKey + "x"));
        Assert.Equal(HttpStatusCode.Unauthorized, await Get(ApiKey));
        Assert.Equal(HttpStatusCode.OK, await Get(GwKey));
        await app.StopAsync();
    }

    [Theory]
    [InlineData("emrullahyz", "emrullahyz")]
    [InlineData(" muhasebe ", "muhasebe")]
    [InlineData("a", null)]                 // kural dışı
    [InlineData("kötü ad", null)]
    [InlineData("", null)]
    public void KullaniciBasligi(string header, string? expected)
    {
        var ctx = new DefaultHttpContext();
        ctx.Request.Headers[GatewaySetup.UserHeader] = header;
        ctx.Request.Headers[GatewaySetup.ClientIpHeader] = "not-an-ip";
        Assert.Equal(expected, GatewaySetup.WebUser(ctx));
        Assert.Null(GatewaySetup.ClientIp(ctx));
    }
}
