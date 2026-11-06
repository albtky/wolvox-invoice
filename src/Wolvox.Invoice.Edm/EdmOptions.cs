namespace Wolvox.Invoice.Edm;

/// <summary>EDM web servisi ayarları (.env). Şifre hiçbir yerde loglanmaz/yazdırılmaz.</summary>
public sealed record EdmOptions(
    Uri Url,
    string User,
    string Password,
    string Environment,    // test | prod
    bool SendEnabled,      // false: hiçbir fatura gönderilmez
    bool DraftOnly,        // true: gönderim yalnızca taslak
    string? BackdateSeriesEArchive = null,   // geriye tarihli e-Arşiv faturada EDM'den istenen yan seri (ör. YZC); boş: EDM ana seriyi kendisi seçer
    string? BackdateSeriesEInvoice = null)   // aynısı e-Fatura için (ayrı seri türü)
{
    private static readonly System.Text.RegularExpressions.Regex SeriesPattern = new("^[A-Z0-9]{3}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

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
            Flag("EDM_SEND_ENABLED", false), Flag("EDM_DRAFT_ONLY", true),
            ParseSeries("EDM_EARSIV_BACKDATE_SERIES", env.GetValueOrDefault("EDM_EARSIV_BACKDATE_SERIES")),
            ParseSeries("EDM_EFATURA_BACKDATE_SERIES", env.GetValueOrDefault("EDM_EFATURA_BACKDATE_SERIES")));
    }

    /// <summary>EDM seri kodu: 3 harf / rakam (PBS, PBA, YZC, YZ1 …), büyük harfe çevrilir. Boş → null; geçersiz → açık hata (yazım hatası sessizce yutulmasın).</summary>
    public static string? ParseSeries(string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Trim().ToUpperInvariant();
        if (!SeriesPattern.IsMatch(s))
            throw new InvalidOperationException($".env {key}: EDM seri kodu 3 harf / rakamdan oluşmalı (ör. YZC); verilen değer geçersiz.");
        return s;
    }

    /// <summary>
    /// EDM'ye numara ürettirirken (<c>GENERATEINVOICEIDONLOAD</c>) İSTENECEK seri: fatura tarihi bugünden ESKİ (geriye tarihli) ve bu belge türü için yan seri tanımlıysa o seri
    /// (<c>HEADER/INVOICESERIAL_REQUESTED</c>); aksi halde null → EDM ana seriyi kendisi seçer. Ana seride daha ileri tarihli fatura varken geriye tarihli fatura aynı serinin
    /// numarasını alamaz ("üretilen fatura numarası daha önce kullanılmış / belge tarihine uygun belge no üretilemedi"); yan seri bunu çözer.
    /// </summary>
    public string? RequestedSeries(bool eArchive, DateTime invoiceDate, DateTime today) =>
        invoiceDate.Date < today.Date ? (eArchive ? BackdateSeriesEArchive : BackdateSeriesEInvoice) : null;

    /// <summary>Şifresiz özet (log/ekran için).</summary>
    public override string ToString() =>
        $"{Url.GetLeftPart(UriPartial.Path)} ortam={Environment} gönderim={(SendEnabled ? "AÇIK" : "kapalı")} taslak={(DraftOnly ? "evet" : "hayır")}" +
        (BackdateSeriesEArchive is null && BackdateSeriesEInvoice is null ? "" : $" geriyeTarihliYanSeri(eArşiv={BackdateSeriesEArchive ?? "-"}, eFatura={BackdateSeriesEInvoice ?? "-"})");
}
