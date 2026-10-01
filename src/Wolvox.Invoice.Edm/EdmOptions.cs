namespace Wolvox.Invoice.Edm;

/// <summary>EDM web servisi ayarları (.env). Şifre hiçbir yerde loglanmaz/yazdırılmaz.</summary>
public sealed record EdmOptions(
    Uri Url,
    string User,
    string Password,
    string Environment,    // test | prod
    bool SendEnabled,      // false: hiçbir fatura gönderilmez
    bool DraftOnly)        // true: gönderim yalnızca taslak
{
    public const string ApplicationName = "PRODOS WOLVOX Fatura Entegrasyonu";
    public const string ChannelName = "PRODOS BILISIM";

    public static EdmOptions FromEnv(IReadOnlyDictionary<string, string> env)
    {
        string Req(string k) => env.TryGetValue(k, out var v) && !string.IsNullOrWhiteSpace(v)
            ? v.Trim() : throw new InvalidOperationException($".env {k} tanımlı değil.");
        bool Flag(string k, bool def) => env.TryGetValue(k, out var v) && bool.TryParse(v, out var b) ? b : def;

        var url = new Uri(Req("EDM_API_URL"));
        if (url.Scheme != Uri.UriSchemeHttps) throw new InvalidOperationException("EDM_API_URL https olmalı.");
        var environment = env.GetValueOrDefault("EDM_API_ENV", "test").Trim().ToLowerInvariant();
        if (environment is not ("test" or "prod")) throw new InvalidOperationException("EDM_API_ENV test veya prod olmalı.");
        return new EdmOptions(url, Req("EDM_API_USER"), Req("EDM_API_PASSWORD"), environment,
            Flag("EDM_SEND_ENABLED", false), Flag("EDM_DRAFT_ONLY", true));
    }

    /// <summary>Şifresiz özet (log/ekran için).</summary>
    public override string ToString() =>
        $"{Url.GetLeftPart(UriPartial.Path)} ortam={Environment} gönderim={(SendEnabled ? "AÇIK" : "kapalı")} taslak={(DraftOnly ? "evet" : "hayır")}";
}
