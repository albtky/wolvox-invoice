using System.Net;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// PHP geçidi: ayrı hosting'deki PHP Kolay Fatura ön yüzü, web arayüzünün iş mantığını (arama, mesajdan doldurma, kur,
/// önizleme, kesme) bu uçlardan kullanır. Giriş, 2FA ve oturum PHP'dedir; geçit yalnızca PHP sunucusunu tanır.
///   - GATEWAY_URLS: API_URLS ve WEB_URLS'den ayrı port. Bu porttan yalnızca /gateway/* hizmet verir; /api/v1 localhost'ta kalır.
///   - GATEWAY_API_KEY: en az 32 karakter, API_KEY'den farklı (yalnızca geçit uçlarına yeter; /api/v1'e geçmez).
///   - GATEWAY_ALLOWED_IPS: dışarıya açıkken zorunlu; PHP sunucusunun çıkış IP'si ya da CIDR, virgülle. Loopback her zaman kabul.
///   - Dışarıya yalnızca HTTPS; sertifika web arayüzüyle ortak (WEB_CERT_*). Düz HTTP yalnızca localhost'a (tünel / yerel deneme).
/// </summary>
public sealed record GatewayOptions(bool Enabled, IReadOnlyList<string> Urls, string? Key, IReadOnlyList<IPNetwork> AllowedNetworks)
{
    public const int MinKeyLength = 32;

    public static GatewayOptions Disabled { get; } = new(false, Array.Empty<string>(), null, Array.Empty<IPNetwork>());

    public static GatewayOptions FromEnv(IReadOnlyDictionary<string, string> env)
    {
        var enabled = env.GetValueOrDefault("GATEWAY_ENABLED")?.Trim().ToLowerInvariant() is "true" or "1";
        return new GatewayOptions(
            enabled,
            WebOptions.SplitUrls(env.GetValueOrDefault("GATEWAY_URLS") is { Length: > 0 } u ? u : "https://0.0.0.0:9443"),
            env.GetValueOrDefault("GATEWAY_API_KEY") is { Length: > 0 } k ? k : null,
            ParseNetworks(env.GetValueOrDefault("GATEWAY_ALLOWED_IPS")));
    }

    /// <summary>"203.0.113.7, 198.51.100.0/24, 2001:db8::/32" → ağlar. Tek IP /32 (/128) sayılır.</summary>
    public static IReadOnlyList<IPNetwork> ParseNetworks(string? value)
    {
        var list = new List<IPNetwork>();
        foreach (var raw in (value ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var text = raw.Contains('/') ? raw
                : IPAddress.TryParse(raw, out var a) ? $"{a}/{(a.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? 128 : 32)}"
                : throw new InvalidOperationException($"GATEWAY_ALLOWED_IPS geçersiz: {raw}");
            if (!IPNetwork.TryParse(text, out var n))
                throw new InvalidOperationException($"GATEWAY_ALLOWED_IPS geçersiz: {raw} (CIDR'de ağ adresi kullanın, ör. 198.51.100.0/24).");
            list.Add(n);
        }
        return list;
    }

    public IReadOnlyList<int> Ports => Urls.Select(u => WebOptions.ParseUrl(u).Port).Distinct().ToList();

    public bool UsesHttps => Urls.Any(u => WebOptions.ParseUrl(u).Scheme == "https");

    public bool ListensPublicly => Urls.Any(u => !WebOptions.IsLoopback(WebOptions.ParseUrl(u).Host));

    /// <summary>İstek bu IP'den kabul edilir mi? Loopback (aynı makine, tünel) her zaman; diğerleri yalnızca listedeyse.</summary>
    public bool IsAllowed(IPAddress? ip)
    {
        if (ip is null) return false;
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return IPAddress.IsLoopback(ip) || AllowedNetworks.Any(n => n.Contains(ip));
    }

    /// <summary>Güvensiz yapılandırmada açık hata (servis başlamaz).</summary>
    public void Validate(IEnumerable<string> apiUrls, WebOptions web, string apiKey)
    {
        if (!Enabled) return;
        if (Urls.Count == 0) throw new InvalidOperationException("GATEWAY_URLS boş.");
        if (Key is null || Key.Length < MinKeyLength)
            throw new InvalidOperationException($"GATEWAY_API_KEY tanımlı değil veya çok kısa (en az {MinKeyLength} karakter).");
        if (Key == apiKey)
            throw new InvalidOperationException("GATEWAY_API_KEY, API_KEY ile aynı olamaz (geçit anahtarı /api/v1'e erişmemeli).");
        var taken = apiUrls.Select(u => WebOptions.ParseUrl(u).Port).ToHashSet();
        if (web.Enabled) taken.UnionWith(web.Ports);
        foreach (var url in Urls)
        {
            var (scheme, host, port) = WebOptions.ParseUrl(url);
            if (scheme is not ("http" or "https")) throw new InvalidOperationException($"Geçersiz GATEWAY_URLS: {url}");
            if (taken.Contains(port))
                throw new InvalidOperationException($"GATEWAY_URLS portu ({port}) API_URLS / WEB_URLS ile aynı olamaz.");
            if (scheme == "http" && !WebOptions.IsLoopback(host))
                throw new InvalidOperationException(
                    $"PHP geçidi düz HTTP ile dışarıya açılamaz ({url}). HTTPS kullanın (WEB_CERT_PATH) ya da tünel arkasında yalnızca localhost'a bağlayın.");
        }
        if (ListensPublicly && AllowedNetworks.Count == 0)
            throw new InvalidOperationException("PHP geçidi dışarıya açıkken GATEWAY_ALLOWED_IPS zorunlu (PHP sunucusunun çıkış IP'si).");
        if (UsesHttps) web.ValidateCertificate();
    }

    public override string ToString() =>
        !Enabled ? "kapalı" : $"{string.Join(";", Urls)}, izinli: {(AllowedNetworks.Count == 0 ? "yalnızca localhost" : string.Join(", ", AllowedNetworks))}";
}
