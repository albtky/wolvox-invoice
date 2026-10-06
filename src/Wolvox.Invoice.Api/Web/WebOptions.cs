namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Web arayüzü ayarları (.env). İnternete açık çalışabilir; bu yüzden başlangıçta sıkı denetlenir:
///   - WEB_URLS: entegrasyon API'sinden (API_URLS) ayrı port(lar). /api/* web portundan, arayüz API portundan erişilemez.
///   - HTTPS zorunlu. Sertifika: WEB_CERT_PATH = .pfx/.p12 (+ WEB_CERT_PASSWORD) ya da Let's Encrypt tipi PEM
///     (.crt/.pem + WEB_CERT_KEY_PATH özel anahtar [+ WEB_CERT_CHAIN_PATH ara sertifika paketi]). Dosyalar git dışı config/certs/.
///     Düz HTTP yalnızca localhost'ta: ters vekil/tünel arkasında (WEB_BEHIND_PROXY=true; X-Forwarded-Proto: https) ya da yerel geliştirmede.
///   - WEB_REQUIRE_2FA (varsayılan true), WEB_SESSION_MINUTES (varsayılan 30, kayan), WEB_USERS_DB (varsayılan data/web.db).
/// </summary>
public sealed record WebOptions(
    bool Enabled, IReadOnlyList<string> Urls, string? CertPath, string? CertPassword, bool BehindProxy, bool RequireTotp,
    int SessionMinutes, string UsersDbPath, string Issuer, string? CertKeyPath = null, string? CertChainPath = null)
{
    public static readonly TimeSpan AbsoluteSessionLimit = TimeSpan.FromHours(12);

    public static WebOptions FromEnv(IReadOnlyDictionary<string, string> env, string root)
    {
        bool B(string k, bool d) => env.GetValueOrDefault(k)?.Trim().ToLowerInvariant() switch { "true" or "1" => true, "false" or "0" => false, _ => d };
        var db = env.GetValueOrDefault("WEB_USERS_DB") is { Length: > 0 } p ? p : Path.Combine("data", "web.db");
        string? F(string key) => env.GetValueOrDefault(key) is { Length: > 0 } v ? (Path.IsPathRooted(v) ? v : Path.Combine(root, v)) : null;
        return new WebOptions(
            B("WEB_ENABLED", false),
            SplitUrls(env.GetValueOrDefault("WEB_URLS") is { Length: > 0 } u ? u : "https://0.0.0.0:8443"),
            F("WEB_CERT_PATH"),
            env.GetValueOrDefault("WEB_CERT_PASSWORD"),
            B("WEB_BEHIND_PROXY", false),
            B("WEB_REQUIRE_2FA", true),
            int.TryParse(env.GetValueOrDefault("WEB_SESSION_MINUTES"), out var m) && m is >= 5 and <= 480 ? m : 30,
            Path.IsPathRooted(db) ? db : Path.Combine(root, db),
            env.GetValueOrDefault("WEB_TOTP_ISSUER") is { Length: > 0 } i ? i : "PRODOS WOLVOX Fatura",
            F("WEB_CERT_KEY_PATH"),
            F("WEB_CERT_CHAIN_PATH"));
    }

    public bool UsesHttps => Urls.Any(u => ParseUrl(u).Scheme == "https");

    public static IReadOnlyList<string> SplitUrls(string urls) =>
        urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>Kestrel adresi (http://*:80, https://0.0.0.0:443, http://localhost:8080) → (şema, host, port).</summary>
    public static (string Scheme, string Host, int Port) ParseUrl(string url)
    {
        var u = new Uri(url.Replace("://*", "://wildcard.invalid").Replace("://+", "://wildcard.invalid"));
        var host = u.Host == "wildcard.invalid" ? "*" : u.Host;
        return (u.Scheme, host, u.Port);
    }

    public static bool IsLoopback(string host) =>
        host is "localhost" or "127.0.0.1" or "[::1]" or "::1";

    public IReadOnlyList<int> Ports => Urls.Select(u => ParseUrl(u).Port).Distinct().ToList();

    /// <summary>
    /// Yalnızca localhost'a düz HTTP (vekilsiz): yerel geliştirme. Çerezler Secure/__Host- olamaz (CSRF sistemi HTTP'de
    /// Secure çereze izin vermez). Validate dışarıya düz HTTP'yi zaten reddeder; HTTPS ve vekil arkasında Secure zorunlu.
    /// </summary>
    public bool LocalDevelopmentHttp => !BehindProxy && Urls.All(u => ParseUrl(u).Scheme == "http");

    /// <summary>Güvensiz yapılandırmada açık hata (servis başlamaz).</summary>
    public void Validate(IEnumerable<string> apiUrls)
    {
        if (!Enabled) return;
        if (Urls.Count == 0) throw new InvalidOperationException("WEB_URLS boş.");
        var apiPorts = apiUrls.Select(u => ParseUrl(u).Port).ToHashSet();
        foreach (var url in Urls)
        {
            var (scheme, host, port) = ParseUrl(url);
            if (apiPorts.Contains(port))
                throw new InvalidOperationException($"WEB_URLS portu ({port}) API_URLS ile aynı olamaz: entegrasyon API'si internete açılmamalı.");
            if (scheme == "http" && !IsLoopback(host))
                throw new InvalidOperationException(
                    $"Web arayüzü düz HTTP ile dışarıya açılamaz ({url}). HTTPS kullanın (WEB_CERT_PATH) ya da ters vekil/tünel arkasında " +
                    "yalnızca localhost'a bağlayın (WEB_BEHIND_PROXY=true).");
            if (scheme is not ("http" or "https")) throw new InvalidOperationException($"Geçersiz WEB_URLS: {url}");
        }
        if (UsesHttps) ValidateCertificate();
        if (BehindProxy && Urls.Any(u => !IsLoopback(ParseUrl(u).Host)))
            throw new InvalidOperationException("WEB_BEHIND_PROXY=true iken WEB_URLS yalnızca localhost'a bağlanmalı (vekil aynı makinede).");
    }

    /// <summary>HTTPS sertifika dosyaları (web arayüzü ve PHP geçidi ortak kullanır).</summary>
    public void ValidateCertificate()
    {
        if (CertPath is null || !File.Exists(CertPath))
            throw new InvalidOperationException("HTTPS için WEB_CERT_PATH gerekli ve dosya bulunmalı (.pfx ya da .crt/.pem).");
        if (!WebCertificate.IsPkcs12(CertPath) && (CertKeyPath is null || !File.Exists(CertKeyPath)))
            throw new InvalidOperationException("PEM sertifika (.crt/.pem) için özel anahtar dosyası WEB_CERT_KEY_PATH gerekli ve bulunmalı.");
        if (CertChainPath is not null && !File.Exists(CertChainPath))
            throw new InvalidOperationException("WEB_CERT_CHAIN_PATH dosyası bulunamadı.");
    }

    public override string ToString() =>
        $"WebOptions {{ Enabled = {Enabled}, Urls = {string.Join(";", Urls)}, BehindProxy = {BehindProxy}, RequireTotp = {RequireTotp}, " +
        $"SessionMinutes = {SessionMinutes}{(Enabled && LocalDevelopmentHttp ? ", YEREL GELİŞTİRME (HTTP, Secure çerez yok)" : "")} }}";
}
